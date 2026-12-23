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

    private static string Read(string relativePath) =>
        File.ReadAllText(Path.Combine(RepositoryRoot.Find(), relativePath));
}
