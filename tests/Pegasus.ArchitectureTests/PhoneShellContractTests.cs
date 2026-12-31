namespace Pegasus.ArchitectureTests;

/// <summary>
/// Issue 3032: a phone's bottom bar is fixed over the page, so whatever reaches
/// the foot of the screen has to add its height (<c>--tab-bar-h</c>, which is
/// nothing from 600px up), and a menu item that opens a dialog is hidden when
/// the dialog closes, so focus goes back to the menu's own button.
/// </summary>
public sealed class PhoneShellContractTests
{
    [Fact]
    public void WhatReachesTheFootOfTheScreenLeavesRoomForThePhoneBar()
    {
        var site = Read("src/Pegasus.Web/wwwroot/css/site.css");

        Assert.Contains("--tab-bar-h:0px;", site, StringComparison.Ordinal);
        Assert.Contains("--tab-bar-h:calc(56px + env(safe-area-inset-bottom,0px))", site, StringComparison.Ordinal);
        Assert.Contains("html{scroll-padding-bottom:calc(var(--tab-bar-h) + 12px)}", site, StringComparison.Ordinal);
        Assert.Contains(".app-main{padding-bottom:calc(var(--tab-bar-h) + 16px)}", site, StringComparison.Ordinal);
        Assert.Contains(".toast-region{bottom:calc(var(--tab-bar-h) + 10px)}", site, StringComparison.Ordinal);
        Assert.Contains("var(--tab-bar-h)", Read("src/Pegasus.Web/wwwroot/css/upload.css"), StringComparison.Ordinal);
    }

    /// <summary>
    /// A dialog, the image viewer and an expanded panel cover the bar, so each
    /// keeps its own foot clear of the phone's strip there.
    /// </summary>
    [Fact]
    public void WhatCoversThePhoneBarKeepsClearOfTheFootOfTheScreen()
    {
        var site = Read("src/Pegasus.Web/wwwroot/css/site.css");

        Assert.Contains("body :is(.case-viewer,.panel.is-expanded){padding-bottom:env(safe-area-inset-bottom,0px)}", site, StringComparison.Ordinal);
        Assert.Matches(@"\.dialog-backdrop>\.dialog\{width:100%!important;[^}]*padding-bottom:env\(safe-area-inset-bottom,0px\)", site);
    }

    [Fact]
    public void ClosingADialogOpenedFromAMenuReturnsFocusToTheMenusButton()
    {
        var script = Read("src/Pegasus.Web/wwwroot/js/site.js");

        Assert.Contains("invoker.closest('details[data-menu]:not([open])')", script, StringComparison.Ordinal);
        Assert.Contains("(menu ? menu.querySelector('summary') : invoker).focus();", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// On a phone the send-e-mail dialogue is one scrolling page, so the
    /// conversation in it has no scroll for site.js to place; it is placed when
    /// the window is wide enough for it to scroll again.
    /// </summary>
    [Fact]
    public void TheSendEmailDialogueScrollsAsOnePageOnAPhone()
    {
        var site = Read("src/Pegasus.Web/wwwroot/css/site.css");
        var phone = site[site.IndexOf("/* The one send-e-mail dialogue on a phone", StringComparison.Ordinal)..];

        Assert.Matches(@"^[^@]*@media\(max-width:599px\)\{", phone);
        Assert.Matches(@"\.mail-compose-dialog \.dialog-body\.mail-compose-body\{[^}]*overflow:auto", phone);
        Assert.Matches(@"\.mail-compose-conversation\{[^}]*overflow:visible", phone);
        Assert.Matches(@"\.mail-compose-footer\{position:sticky;bottom:0", phone);
        Assert.Contains(
            "window.matchMedia('(min-width: 600px)').addEventListener('change'",
            Read("src/Pegasus.Web/wwwroot/js/site.js"),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// The Response Needed tag's cross and its add button are pressed at 44px
    /// on a phone like every other button, with no second press area around one.
    /// </summary>
    [Fact]
    public void TheResponseNeededButtonsTakeTheSamePressAsEveryOtherOnAPhone()
    {
        var site = Read("src/Pegasus.Web/wwwroot/css/site.css");
        var inbox = Read("src/Pegasus.Web/wwwroot/css/inbox.css");

        Assert.DoesNotContain("response-tag", site, StringComparison.Ordinal);
        Assert.Contains(".response-tag-remove { width: 44px;", inbox, StringComparison.Ordinal);
        Assert.Contains(".inbox-subject-line .response-tag-add::after { content: none; }", inbox, StringComparison.Ordinal);
    }

    /// <summary>
    /// The Case page's section row stays under the utility bar while its ribbon
    /// scrolls away. The whole measured block sticks, at a top that leaves only
    /// the row, so the script's reading line and every jump keep one measure.
    /// </summary>
    [Fact]
    public void TheCasePagesSectionRowStaysInViewOnAPhone()
    {
        var phone = CasePhoneRules();

        Assert.Contains(
            "position:sticky;top:calc(var(--env-banner-h) + var(--utility-h) + var(--section-row-h) - var(--sticky-h,9999px))",
            phone,
            StringComparison.Ordinal);
        Assert.Contains(
            ".case-record .section-row:has(>.section-menu:not([hidden])){height:var(--section-row-h)}",
            phone,
            StringComparison.Ordinal);
        Assert.Contains(
            ".case-record .sticky-block:has(.ribbon :is(:focus-visible,details[open])){position:static}",
            phone,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// Next action is drawn first in the aside by order alone, so the keyboard
    /// and a screen reader have to be told to follow the cards as drawn.
    /// </summary>
    [Fact]
    public void NextActionLeadsTheCasePageOnAPhoneInReadingOrderToo()
    {
        var phone = CasePhoneRules();

        Assert.Contains(".case-record .workspace-aside>[data-next-action]{order:-1}", phone, StringComparison.Ordinal);
        Assert.Matches(@"\.case-record \.workspace\{[^}]*reading-flow:grid-order", phone);
        Assert.Matches(@"\.case-record \.workspace-aside\{[^}]*reading-flow:grid-order", phone);
    }

    /// <summary>
    /// The section button opens the links, and a link, Escape, a press
    /// elsewhere or focus leaving the row closes them.
    /// </summary>
    [Fact]
    public void TheSectionButtonOpensAndClosesTheSectionLinks()
    {
        var script = Read("src/Pegasus.Web/wwwroot/js/case-workspace.js");

        Assert.Contains("sectionMenu.hidden = false;", script, StringComparison.Ordinal);
        Assert.Contains("nav.parentNode.addEventListener('focusout'", script, StringComparison.Ordinal);
        Assert.Contains("if (within) { sectionMenu.focus(); }", script, StringComparison.Ordinal);
        Assert.Matches(@"event\.preventDefault\(\);\s*openSectionMenu\(false\);", script);
    }

    /// <summary>
    /// A full-screen Repair Spec keeps its heading, which holds the button that
    /// closes it, in view: a phone has no Escape key.
    /// </summary>
    [Fact]
    public void AFullScreenPanelsHeadingStaysInViewOnAPhone()
    {
        Assert.Contains(
            ".panel.is-expanded>.panel-head{position:sticky;top:0",
            Read("src/Pegasus.Web/wwwroot/css/site.css"),
            StringComparison.Ordinal);
        var phone = CasePhoneRules();
        Assert.Contains(".case-record .record-section:not(.is-expanded)>.panel-head{position:relative}", phone, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"\.record-section>\.panel-head\{[^}]*position:", phone);
    }

    /// <summary>
    /// The queue line and the Kinds button are drawn, and what they open is
    /// folded, on a phone only: from 600px up the list and the chips always show.
    /// </summary>
    [Fact]
    public void TheQueueLineAndTheKindsButtonFoldOnAPhoneOnly()
    {
        var (casesWide, casesPhone) = Split("cases-index.css");
        Assert.Matches(@"\.cases-queue-fold,\s*\.cases-sort \{ display: none; \}", casesWide);
        Assert.Contains(".cases-queue-fold:not([open]) + .scope-list { display: none; }", casesPhone, StringComparison.Ordinal);

        var (workWide, workPhone) = Split("work-centre.css");
        Assert.Contains(".wc-kinds { display: none; }", workWide, StringComparison.Ordinal);
        Assert.Contains(".wc-toolbar:has(> .wc-kinds:not([open])) + .wc-filters { display: none; }", workPhone, StringComparison.Ordinal);
        // The WhatsApp page's cards share this wrapper and keep its spacing.
        Assert.DoesNotMatch(@"(?m)^\s*\.wc-stats-grid \{", workPhone);

        static (string Wide, string Phone) Split(string file)
        {
            var css = Read("src/Pegasus.Web/wwwroot/css/" + file);
            var at = css.IndexOf("@media (max-width: 599px)", StringComparison.Ordinal);
            Assert.True(at > 0);
            return (css[..at], css[at..]);
        }
    }

    /// <summary>
    /// The Work Centre's refresh replaces the page's body: the strip goes back
    /// to the tab in view and Kinds stays as it was left. With no work there is
    /// no strip.
    /// </summary>
    [Fact]
    public void ARefreshKeepsThePhonesStripAndKindsAsTheyWere()
    {
        var script = Read("src/Pegasus.Web/wwwroot/js/work-centre.js");

        Assert.Contains("var tab = strip && strip.querySelector('[aria-selected=\"true\"]');", script, StringComparison.Ordinal);
        Assert.Matches(@"nextKinds\.open = kinds\.open;[\s\S]*live\.replaceWith\(adopted\);\s*restoreScroll\(adopted, savedScroll\);\s*showCurrentTab\(\);", script);
    }

    /// <summary>
    /// A phone draws Activity under the panel of tabs, and the script moves it
    /// there, so reading and tab order match; a refresh draws the body again and
    /// moves it again. With script off the strip of tabs wraps, so the open tab
    /// shows (#3124).
    /// </summary>
    [Fact]
    public void APhonesActivityFollowsTheTabsAndAScriptlessStripShowsTheOpenTab()
    {
        var script = Read("src/Pegasus.Web/wwwroot/js/work-centre.js");
        Assert.Contains("var home = phone.matches ? current : grid;", script, StringComparison.Ordinal);
        Assert.Contains("phone.addEventListener('change', placeActivity);", script, StringComparison.Ordinal);
        Assert.Matches(@"live\.replaceWith\(adopted\);\s*restoreScroll\(adopted, savedScroll\);\s*showCurrentTab\(\);\s*placeActivity\(\);", script);

        var css = Read("src/Pegasus.Web/wwwroot/css/work-centre.css");
        Assert.Matches(@"@media \(max-width: 599px\) and \(scripting: none\) \{\s*\.wc-panel-head \.wc-tabs \{ flex-wrap: wrap; \}", css);
    }

    /// <summary>The phone rules stand last in the Case page's stylesheet, so they win over the rules they answer.</summary>
    private static string CasePhoneRules()
    {
        var css = Read("src/Pegasus.Web/wwwroot/css/case-workspace.css");
        var phone = css[css.IndexOf("/* ==== phone ==== */", StringComparison.Ordinal)..];
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(phone, "@media"));
        Assert.Contains("@media(max-width:599px){", phone, StringComparison.Ordinal);
        return phone;
    }

    private static string Read(string relativePath) =>
        File.ReadAllText(Path.Combine(RepositoryRoot.Find(), relativePath));
}
