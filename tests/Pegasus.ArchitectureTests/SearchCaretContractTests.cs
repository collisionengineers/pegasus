using System.Text.RegularExpressions;

namespace Pegasus.ArchitectureTests;

public sealed class SearchCaretContractTests
{
    private static readonly string[] MailResultKeys =
        ["mail-scopes", "mail-toolbar-meta", "mail-bulk", "mail-ledger-head", "mail-list", "mail-pages"];

    private static readonly string[] PhotoResultKeys =
    [
        "photo-tabs", "photo-direct-scopes", "photo-direct-clear", "photo-direct-list", "photo-direct-pages",
        "photo-standing-directory", "photo-standing-total", "photo-standing-clear", "photo-standing-list", "photo-standing-pages"
    ];

    [Fact]
    public void SharedSearchHandlerKeepsTheLiveFormAndUsesOnlyCurrentSameOriginResults()
    {
        var script = Source("src", "Pegasus.Web", "wwwroot", "js", "site.js");

        Assert.Contains("form.hasAttribute('data-search-fetch')", script, StringComparison.Ordinal);
        Assert.Contains("search.addEventListener('input', function () {", script, StringComparison.Ordinal);
        Assert.Contains("window.fetch(requestUrl.toString(), options)", script, StringComparison.Ordinal);
        Assert.Contains("revision !== state.revision", script, StringComparison.Ordinal);
        Assert.Contains("landed.origin !== window.location.origin", script, StringComparison.Ordinal);
        Assert.Contains("history.replaceState", script, StringComparison.Ordinal);
        Assert.Contains("url.search = query.toString()", script, StringComparison.Ordinal);
        Assert.Contains("window.HTMLFormElement.prototype.submit.call(state.form)", script, StringComparison.Ordinal);
        Assert.Contains("form.hasAttribute('data-search-fetch-native-selects')", script, StringComparison.Ordinal);
        Assert.Contains("event.target.hasAttribute('data-auto-submit-native')", script, StringComparison.Ordinal);
        var nativeControl = script.IndexOf("if (event.target instanceof HTMLSelectElement || event.target.hasAttribute('data-auto-submit-native'))", StringComparison.Ordinal);
        var invalidate = script.IndexOf("invalidate(state);", nativeControl, StringComparison.Ordinal);
        var nativeSubmit = script.IndexOf("form.submit();", invalidate, StringComparison.Ordinal);
        var fetchResults = script.IndexOf("requestResults(state);", nativeSubmit, StringComparison.Ordinal);
        Assert.True(nativeControl >= 0 && nativeControl < invalidate && invalidate < nativeSubmit && nativeSubmit < fetchResults);
        Assert.Contains("window.addEventListener('pageshow', function (event)", script, StringComparison.Ordinal);
        Assert.Contains("window.addEventListener('pagehide'", script, StringComparison.Ordinal);
        Assert.Contains("if (!event.persisted) { return; }", script, StringComparison.Ordinal);
        Assert.Contains("requestKey(currentUrl) !== state.appliedKey", script, StringComparison.Ordinal);
        Assert.Contains("state.appliedKey = requestKey(requestUrl)", script, StringComparison.Ordinal);
        var installStart = script.IndexOf("function installResults(", StringComparison.Ordinal);
        Assert.True(installStart >= 0);
        var requestStart = script.IndexOf("function requestResults(", installStart, StringComparison.Ordinal);
        Assert.True(requestStart > installStart);
        Assert.DoesNotContain(".value =", script[installStart..requestStart], StringComparison.Ordinal);
    }

    [Fact]
    public void FiveSearchFormsHaveStableServerRenderedResultsIncludingEmptyStates()
    {
        var contacts = Source("src", "Pegasus.Web", "Pages", "Administration", "Contacts", "Index.cshtml");
        var cases = Source("src", "Pegasus.Web", "Pages", "Cases", "Index.cshtml");
        var mail = Source("src", "Pegasus.Web", "Pages", "Mail", "Index.cshtml");
        var photos = Source("src", "Pegasus.Web", "Pages", "PhotoCapture", "Index.cshtml");
        var freshness = Source("src", "Pegasus.Web", "Pages", "Shared", "_FreshnessBanner.cshtml");

        Assert.Contains("data-auto-submit-results=\"freshness-actions\"", freshness, StringComparison.Ordinal);

        Assert.Equal(1, CountAttribute(contacts, "data-search-fetch"));
        Assert.Contains("data-auto-submit-results=\"contacts-empty\"", contacts, StringComparison.Ordinal);
        Assert.Contains("@if (Model.Contacts.Count == 0)", contacts, StringComparison.Ordinal);
        Assert.Contains("data-auto-submit-results=\"contacts-panels\"", contacts, StringComparison.Ordinal);
        Assert.Contains("data-auto-submit-results=\"contacts-create-links\"", contacts, StringComparison.Ordinal);

        Assert.Equal(1, CountAttribute(cases, "data-search-fetch"));
        Assert.Contains("data-search-fetch-native-selects", cases, StringComparison.Ordinal);
        Assert.Contains("data-auto-submit-results=\"cases-clear\"", cases, StringComparison.Ordinal);
        Assert.Contains("data-auto-submit-results=\"cases-table\"", cases, StringComparison.Ordinal);
        var filterForm = cases.IndexOf("data-search-fetch-native-selects", StringComparison.Ordinal);
        var urgencyFilter = cases.IndexOf("id=\"queue-urgent\"", StringComparison.Ordinal);
        var filterFormEnd = cases.IndexOf("</form>", filterForm, StringComparison.Ordinal);
        Assert.True(filterForm < urgencyFilter && urgencyFilter < filterFormEnd);
        Assert.Contains("class=\"cases-urgent-toggle", cases, StringComparison.Ordinal);
        Assert.Contains("formaction=\"/Cases#queue-urgent\"", cases, StringComparison.Ordinal);
        Assert.Contains("aria-pressed=\"@(Model.UrgentOnly ? \"true\" : \"false\")\"", cases, StringComparison.Ordinal);
        Assert.Contains("name=\"urgent\" value=\"@(Model.UrgentOnly ? \"false\" : \"true\")\"", cases, StringComparison.Ordinal);
        Assert.Contains("<input type=\"hidden\" name=\"urgent\" value=\"true\" />", cases, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"urgent\" value=\"true\" data-auto-submit-native", cases, StringComparison.Ordinal);
        var table = cases.IndexOf("data-auto-submit-results=\"cases-table\"", StringComparison.Ordinal);
        var marker = cases.IndexOf("@if (row.IsUrgent)", table, StringComparison.Ordinal);
        var pages = cases.IndexOf("data-auto-submit-results=\"cases-pages\"", table, StringComparison.Ordinal);
        Assert.True(table >= 0 && marker > table && pages > marker);
        Assert.Contains("status status--urgent status--plain", cases, StringComparison.Ordinal);
        Assert.Contains("@IconSprite.Href(\"icon-zap\")", cases, StringComparison.Ordinal);
        Assert.Contains("[\"urgent\"] = Model.UrgentOnly ? \"true\" : null", cases, StringComparison.Ordinal);
        var casesScript = Source("src", "Pegasus.Web", "wwwroot", "js", "cases-index.js");
        Assert.Contains("bindCasesIndex(document);", casesScript, StringComparison.Ordinal);
        Assert.Contains(".push(bindCasesIndex);", casesScript, StringComparison.Ordinal);
        Assert.Contains("form.addEventListener('change', nameControl, true);", casesScript, StringComparison.Ordinal);
        Assert.Contains("data-auto-submit-results=\"cases-pages\"", cases, StringComparison.Ordinal);
        Assert.Contains("@if (Model.Rows.Count == 0)", cases, StringComparison.Ordinal);

        Assert.Equal(1, CountAttribute(mail, "data-search-fetch"));
        foreach (var key in MailResultKeys)
        {
            Assert.Contains($"data-auto-submit-results=\"{key}\"", mail, StringComparison.Ordinal);
        }
        Assert.Contains("Model.Results.Items.Count == 0", mail, StringComparison.Ordinal);

        Assert.Equal(2, CountAttribute(photos, "data-search-fetch"));
        foreach (var key in PhotoResultKeys)
        {
            Assert.Contains($"data-auto-submit-results=\"{key}\"", photos, StringComparison.Ordinal);
        }
        Assert.Equal(2, Count(photos, "@if (Model.Rows.Count == 0)"));
    }

    [Fact]
    public void TopSearchUsesSharedCasePickerAndLeavesCommandPaletteOnCtrlK()
    {
        var site = Source("src", "Pegasus.Web", "wwwroot", "js", "site.js");
        var layout = Source("src", "Pegasus.Web", "Pages", "Shared", "_Layout.cshtml");
        var css = Source("src", "Pegasus.Web", "wwwroot", "css", "site.css");
        var standalonePicker = Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "case-picker.js");

        Assert.False(File.Exists(standalonePicker), "case-picker.js is folded into site.js.");
        Assert.DoesNotContain("data-command-input", site, StringComparison.Ordinal);
        Assert.DoesNotContain("data-command-input", layout, StringComparison.Ordinal);
        Assert.Contains("window.pegasusOpenCommandPalette = open;", site, StringComparison.Ordinal);
        Assert.Contains("if (control && key === 'k')", site, StringComparison.Ordinal);

        // Locate the folded picker IIFE by its own export rather than comment text.
        var exportAt = site.IndexOf("window.pegasusBindCasePickers = bindAll;", StringComparison.Ordinal);
        Assert.True(exportAt >= 0, "The folded picker must expose pegasusBindCasePickers.");
        var pickerStart = site.LastIndexOf("(function () {", exportAt, StringComparison.Ordinal);
        var pickerEnd = site.IndexOf("})();", exportAt, StringComparison.Ordinal);
        Assert.True(pickerStart >= 0 && pickerEnd > exportAt);
        var picker = site[pickerStart..pickerEnd];

        // Top search input cancels pending work, clears highlight and marks visible rows stale.
        var inputStart = picker.IndexOf("input.addEventListener('input'", StringComparison.Ordinal);
        var keydownStart = picker.IndexOf("input.addEventListener('keydown'", inputStart, StringComparison.Ordinal);
        Assert.True(inputStart >= 0 && keydownStart > inputStart);
        var inputHandler = picker[inputStart..keydownStart];
        Assert.Contains("cancelPending();", inputHandler, StringComparison.Ordinal);
        Assert.Contains("clearHighlight();", inputHandler, StringComparison.Ordinal);
        Assert.Contains("stale = !options.hidden;", inputHandler, StringComparison.Ordinal);

        // Enter branch: never prevents default unconditionally; top search prevents default
        // only for a fresh highlighted option and lets unhighlighted/stale Enter submit /Search.
        var enterStart = picker.IndexOf("event.key === 'Enter'", keydownStart, StringComparison.Ordinal);
        var escapeStart = picker.IndexOf("event.key === 'Escape'", enterStart, StringComparison.Ordinal);
        Assert.True(enterStart >= 0 && escapeStart > enterStart);
        var enterBranch = picker[enterStart..escapeStart];
        var nonSubmit = enterBranch.IndexOf("if (!submitOnEnter)", StringComparison.Ordinal);
        var freshHighlighted = enterBranch.IndexOf("else if (!options.hidden && !stale && list[index])", nonSubmit, StringComparison.Ordinal);
        var submitFallback = enterBranch.IndexOf("} else {", freshHighlighted, StringComparison.Ordinal);
        Assert.True(nonSubmit >= 0 && freshHighlighted > nonSubmit && submitFallback > freshHighlighted);
        Assert.DoesNotContain("preventDefault", enterBranch[..nonSubmit], StringComparison.Ordinal);
        Assert.Contains("event.preventDefault();", enterBranch[nonSubmit..freshHighlighted], StringComparison.Ordinal);
        Assert.Contains("event.preventDefault();", enterBranch[freshHighlighted..submitFallback], StringComparison.Ordinal);
        Assert.Contains("list[index].click();", enterBranch[freshHighlighted..submitFallback], StringComparison.Ordinal);
        Assert.DoesNotContain("preventDefault", enterBranch[submitFallback..], StringComparison.Ordinal);
        Assert.Contains("close();", enterBranch[submitFallback..], StringComparison.Ordinal);

        // Forced-colours selection matches utility-search specificity with paired system colours.
        var forcedColors = css[css.IndexOf("@media(forced-colors:active)", StringComparison.Ordinal)..];
        Assert.Contains(".utility-search .case-picker-options .command-result[aria-selected=\"true\"]", forcedColors, StringComparison.Ordinal);
        Assert.Contains("background:Highlight;color:HighlightText;", forcedColors, StringComparison.Ordinal);
    }

    private static int Count(string source, string value) =>
        (source.Length - source.Replace(value, string.Empty, StringComparison.Ordinal).Length) / value.Length;

    private static int CountAttribute(string source, string attribute) =>
        Regex.Count(source, $@"(?<![\w:-]){Regex.Escape(attribute)}(?=\s|>)", RegexOptions.CultureInvariant);

    private static string Source(params string[] path) =>
        File.ReadAllText(Path.Combine([RepositoryRoot.Find(), .. path]));
}
