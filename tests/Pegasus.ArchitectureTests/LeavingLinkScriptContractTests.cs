namespace Pegasus.ArchitectureTests;

/// <summary>
/// A link click that leaves the page ends edit mode. A modified click does not
/// leave it (ctrl and meta open a tab, shift a window, alt downloads), so
/// neither a Case nor another record gives its edit back for one (#3107).
/// </summary>
public sealed class LeavingLinkScriptContractTests
{
    [Theory]
    [InlineData("case-workspace.js")]
    [InlineData("record-edit.js")]
    public void AModifiedLinkClickKeepsTheEditRunning(string name)
    {
        var script = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", name));
        var listener = script[..script.IndexOf("|| link.hasAttribute('target')", StringComparison.Ordinal)];
        listener = listener[listener.LastIndexOf("document.addEventListener('click'", StringComparison.Ordinal)..];

        foreach (var modifier in new[] { "event.ctrlKey", "event.metaKey", "event.shiftKey", "event.altKey" })
        {
            Assert.Contains(modifier, listener, StringComparison.Ordinal);
        }
    }
}
