using System.Text.RegularExpressions;

namespace Pegasus.Core.Intake;

/// <summary>
/// One whole letter as a letter reader is handed it, from its "Dear Sirs" to
/// its closing line. A page that holds a whole letter is read on its own; a
/// letter whose closing line falls past its own page runs on through the next
/// pages of the same PDF, in page order. Two or more opening lines that a later
/// page repeats from the first are its letterhead and are not read. A value's
/// source stays the page it is printed on, and a value from a scan is judged by
/// the words of exactly the pages it stands on, without those opening lines.
/// </summary>
internal sealed class WholeLetter
{
    private readonly List<(int Start, IntakeContentFragment Page)> pages;
    private readonly string text;
    private readonly int salutationIndex;
    private readonly int closingIndex;

    private WholeLetter(List<(int Start, IntakeContentFragment Page)> pages, string text, int salutationIndex, int closingIndex)
    {
        this.pages = pages;
        this.text = text;
        this.salutationIndex = salutationIndex;
        this.closingIndex = closingIndex;
    }

    /// <summary>The page the salutation is on, and with it everything above it.</summary>
    public IntakeContentFragment FirstPage => pages[0].Page;

    public string Header => text[..salutationIndex];

    public string Body => text[salutationIndex..closingIndex];

    public string Footer => text[closingIndex..];

    /// <summary>
    /// The page a value found in <see cref="Body"/> is printed on, the first one
    /// when it runs onto the next, with the words of every page it stands on.
    /// </summary>
    public IntakeContentFragment PageInBody(Capture value) => PageAt(salutationIndex + value.Index, value.Length);

    /// <summary>The page a value found in <see cref="Footer"/> is printed on, as <see cref="PageInBody"/> gives it.</summary>
    public IntakeContentFragment PageInFooter(Capture value) => PageAt(closingIndex + value.Index, value.Length);

    private IntakeContentFragment PageAt(int start, int length)
    {
        var first = pages.FindLastIndex(page => page.Start <= start);
        return IntakeOcrText.Across(
        [
            .. pages.Skip(first)
                .TakeWhile((page, index) => index == 0 || page.Start < start + length)
                .Select(page => page.Page)
        ]);
    }

    /// <summary>The whole letters in <paramref name="content"/>, in content order.</summary>
    /// <param name="closingFollowsSalutation">
    /// The closing line is looked for only after the salutation, because the
    /// firm's name can also head the letter. Otherwise the first line that
    /// matches is the closing, and one above the salutation reads nothing.
    /// </param>
    public static IEnumerable<WholeLetter> Find(
        IReadOnlyList<IntakeContentFragment> content,
        Regex salutation,
        Regex closing,
        bool closingFollowsSalutation)
    {
        var documents = content.Where(IsPage)
            .OrderBy(fragment => fragment.Locator!.Page)
            .ToLookup(fragment => InstructionExtractionPolicySelector.DocumentIdentity(fragment.SourceLabel), StringComparer.Ordinal);
        foreach (var fragment in content)
        {
            var text = Lines(fragment.Text);
            var dear = salutation.Match(text);
            if (!dear.Success) continue;
            var from = closingFollowsSalutation ? dear.Index + dear.Length : 0;
            var end = closing.Match(text, from);
            var pages = new List<(int Start, IntakeContentFragment Page)> { (0, fragment) };
            if (IsPage(fragment))
            {
                var following = documents[InstructionExtractionPolicySelector.DocumentIdentity(fragment.SourceLabel)]
                    .SkipWhile(page => !ReferenceEquals(page, fragment))
                    .Skip(1);
                var opening = text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                foreach (var page in following)
                {
                    if (end.Success) break;
                    var next = Lines(page.Text);
                    // A page with its own salutation starts another letter.
                    if (salutation.IsMatch(next)) break;
                    var read = WithoutRepeatedOpening(page with { Text = next }, opening);
                    pages.Add((text.Length + 1, read));
                    text = $"{text}\n{read.Text}";
                    end = closing.Match(text, from);
                }
            }

            if (end.Success && end.Index > dear.Index)
                yield return new(pages, text, dear.Index, end.Index);
        }
    }

    // A letterhead printed on every page would otherwise close the letter with
    // the firm's name, or put the firm's address inside a value that crosses
    // the page break. One repeated line is read: it can be the sign-off.
    // An OCR page loses those lines' words with them: a letterhead word is no
    // part of a value, and does not vouch for the same word printed below it.
    private static IntakeContentFragment WithoutRepeatedOpening(IntakeContentFragment page, string[] firstPage)
    {
        var lines = page.Text.Split('\n');
        var repeated = 0;
        var openingLines = 0;
        for (var index = 0; index < lines.Length && repeated < firstPage.Length; index++)
        {
            var line = lines[index].Trim();
            if (line.Length == 0) continue;
            if (!string.Equals(line, firstPage[repeated], StringComparison.Ordinal)) break;
            lines[index] = string.Empty;
            openingLines = index + 1;
            repeated++;
        }

        if (repeated < 2) return page;
        return IntakeOcrText.WithoutOpeningLines(page with { Text = string.Join('\n', lines) }, openingLines);
    }

    private static bool IsPage(IntakeContentFragment fragment) => fragment.Locator is { Kind: IntakeLocatorKind.Page };

    private static string Lines(string value) => value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
}
