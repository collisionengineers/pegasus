using System.Text.RegularExpressions;

namespace Pegasus.ArchitectureTests;

/// <summary>
/// Issues 845 and 846: site.js's arrow-key roving selector names the markup
/// the pages still emit (Cases rows and scope buttons), the scope lists opt
/// in with <c>data-row-list</c>, and the gallery retry binder sits in its own
/// block so the Case page, which has no evidence viewer, still gets it.
/// </summary>
public sealed class RowListAndGalleryScriptContractTests
{
    private static readonly string[] RowSelectorTokens =
        [".row-button", ".scope-button", ".inbox-ledger-row", "tr[data-select-href]", "tr[data-cases-row]"];

    [Fact]
    public void TheRowSelectorCoversCasesRowsAndScopeButtons()
    {
        var site = Read("src/Pegasus.Web/wwwroot/js/site.js");
        var selector = Regex.Match(site, @"var ROW = '([^']+)';", RegexOptions.CultureInvariant);

        Assert.True(selector.Success, "site.js has no ROW selector.");
        foreach (var token in RowSelectorTokens)
        {
            Assert.Contains(token, selector.Groups[1].Value, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("src/Pegasus.Web/Pages/Cases/Index.cshtml", "class=\"scope-list\" data-row-list")]
    [InlineData("src/Pegasus.Web/Pages/Cases/Index.cshtml", "<div class=\"cases-table\" data-row-list data-auto-submit-results=\"cases-table\">")]
    [InlineData("src/Pegasus.Web/Pages/Mail/Index.cshtml", "<div class=\"inbox-ledger\" data-row-list>")]
    public void EveryRovingListOptsIn(string page, string markup) =>
        Assert.Contains(markup, Read(page), StringComparison.Ordinal);

    [Fact]
    public void MountedRovingListRootKeepsItsArrowKeyHandler()
    {
        var site = Read("src/Pegasus.Web/wwwroot/js/site.js");
        var binderStart = site.IndexOf("function bindRowLists(root)", StringComparison.Ordinal);
        Assert.True(binderStart >= 0);
        var binderEnd = site.IndexOf("bindRowLists(document);", binderStart, StringComparison.Ordinal);
        Assert.True(binderEnd > binderStart);
        var binder = site[binderStart..binderEnd];
        Assert.Contains("root.matches('[data-row-list]')", binder, StringComparison.Ordinal);
        Assert.Contains("list.addEventListener('keydown'", binder, StringComparison.Ordinal);
        Assert.Contains("event.key !== 'ArrowDown' && event.key !== 'ArrowUp'", binder, StringComparison.Ordinal);
    }

    [Fact]
    public void TheGalleryRetryBinderIsNotInsideTheEvidenceViewerBlock()
    {
        var site = Read("src/Pegasus.Web/wwwroot/js/site.js").Replace("\r\n", "\n", StringComparison.Ordinal);
        var viewerStart = site.IndexOf("var viewer = document.querySelector('[data-evidence-viewer]');", StringComparison.Ordinal);
        var binder = site.IndexOf("function bindGalleryImages(root)", StringComparison.Ordinal);

        Assert.True(viewerStart >= 0 && binder > viewerStart, "Expected the viewer block and then the gallery binder.");
        // The viewer block closes with its own IIFE terminator before the binder starts.
        Assert.Contains("\n    })();\n", site[viewerStart..binder], StringComparison.Ordinal);
        Assert.Contains(
            "(window.pegasusMountBinders = window.pegasusMountBinders || []).push(bindGalleryImages);",
            site,
            StringComparison.Ordinal);
    }

    private static string Read(string relativePath) =>
        File.ReadAllText(Path.Combine(RepositoryRoot.Find(), relativePath));
}
