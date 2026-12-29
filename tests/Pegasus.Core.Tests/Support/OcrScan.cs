using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.Support;

/// <summary>A scanned page as its completed OCR output gives it to a letter reader: the page's lines and any table.</summary>
internal static class OcrScan
{
    /// <summary>The page's content with one table.</summary>
    public static IntakeContentFragment[] Page(string text, IntakeOcrCell[] cells) =>
        Fragments(
            "uploaded scan.pdf",
            Result(1, text,
                [new(1, cells.Max(cell => cell.Row), cells.Max(cell => cell.Column + cell.ColumnSpan - 1), cells)]));

    /// <summary>One page of a document's plain text.</summary>
    public static IntakeContentFragment TextPage(string text, string document, int number) =>
        Fragments(document, Result(number, text, []))[0];

    private static IntakeOcrResult Result(int number, string text, IReadOnlyList<IntakeOcrTable> tables) =>
        new(
            IntakeOcrState.Completed,
            IntakeOcrProviderIdentity.Provider,
            IntakeOcrProviderIdentity.ModelId,
            IntakeOcrProviderIdentity.ApiVersion,
            "provider-op-1",
            new string('b', 64),
            [
                new(
                    number,
                    text,
                    [.. text.Split('\n').Select(line => new IntakeOcrLine(
                        line,
                        null,
                        [.. line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                            .Select(word => new IntakeOcrWord(word, 0.99, null))]))],
                    tables)
            ]);

    private static IntakeContentFragment[] Fragments(string document, IntakeOcrResult result) =>
        [.. IntakeOcrText.Fragments(document, new string('a', 64), result)];
}
