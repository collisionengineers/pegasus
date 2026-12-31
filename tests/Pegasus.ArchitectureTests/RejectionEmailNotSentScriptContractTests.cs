namespace Pegasus.ArchitectureTests;

/// <summary>
/// The rejection e-mail dialogue a rejected close opens posts once to the
/// server when it closes without a send, and when the page is left with it
/// still open. A refused submit is not taken for a send, and the address is
/// removed before the post so a second close sends nothing.
/// </summary>
public sealed class RejectionEmailNotSentScriptContractTests
{
    [Fact]
    public void TheDialogueDismissalBlockPostsOnceAndRemovesTheAddressBeforeSending()
    {
        var site = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "site.js"));
        var start = site.IndexOf("// --- The rejection e-mail closed without sending", StringComparison.Ordinal);
        Assert.True(start >= 0, "site.js has the rejection e-mail dismissal block.");
        var end = site.IndexOf("})();", start, StringComparison.Ordinal);
        Assert.True(end > start, "The rejection e-mail dismissal block is closed.");
        var block = site[start..end];

        Assert.Contains("mount.addEventListener('pegasus:dialog-close'", block, StringComparison.Ordinal);
        Assert.Contains("window.addEventListener('submit'", block, StringComparison.Ordinal);
        Assert.Contains("event.defaultPrevented", block, StringComparison.Ordinal);
        Assert.Contains("if (dialog === sending) { return; }", block, StringComparison.Ordinal);
        Assert.Contains("window.addEventListener('pagehide'", block, StringComparison.Ordinal);
        Assert.Contains("mount.querySelector('[' + ADDRESS + ']')", block, StringComparison.Ordinal);
        var remove = block.IndexOf("dialog.removeAttribute(ADDRESS);", StringComparison.Ordinal);
        var post = block.IndexOf("navigator.sendBeacon(address, body);", StringComparison.Ordinal);
        Assert.True(remove >= 0 && post > remove, "The address is removed before the post is sent.");
    }
}
