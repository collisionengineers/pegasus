namespace Pegasus.ArchitectureTests;

/// <summary>
/// The Delete case correspondence tick returns to the way its surface draws
/// it each time its form opens: ticked on Send report and the rejection
/// reply, unticked on query and Triage replies. A refused rejection reply
/// retains the choice staff posted. A
/// dialog closed without sending keeps its fields while the page lives, and
/// the Send report dialog is carried across the Case page's in-place updates,
/// so site.js restores every such tick to its own default when its dialog
/// opens. The rejection form draws the posted choice on a refusal. Each
/// surface that offers the tick carries the hook the script reads.
/// </summary>
public sealed class DeleteCaseCorrespondenceTickScriptContractTests
{
    private const string Hook = "data-delete-case-correspondence";

    [Fact]
    public void EachOpenRestoresTheTickItsSurfaceDraws()
    {
        var site = Read("wwwroot", "js", "site.js");
        var ticks = site.IndexOf($"dialog.querySelectorAll('[{Hook}]')", StringComparison.Ordinal);
        Assert.True(ticks >= 0, "site.js reads the ticks of the dialog that opened.");
        var listener = site.LastIndexOf(
            "document.addEventListener('pegasus:dialog-open'", ticks, StringComparison.Ordinal);
        Assert.True(listener >= 0, "The ticks are read when a dialog opens.");
        var end = site.IndexOf("})();", ticks, StringComparison.Ordinal);
        Assert.Contains("tick.checked = tick.defaultChecked;", site[ticks..end], StringComparison.Ordinal);
        Assert.Contains("'template', 'rejectionDeleteCaseCorrespondence'", site, StringComparison.Ordinal);
        Assert.DoesNotContain("tick.checked = false;", site[listener..end], StringComparison.Ordinal);
        Assert.DoesNotContain("tick.checked = true;", site[listener..end], StringComparison.Ordinal);
        // Nothing between the listener and the reset opens another listener.
        Assert.Equal(1, CountOf(site[listener..end], "addEventListener("));
    }

    /// <summary>Send report draws the tick ticked: a fixed attribute, never the posted value.</summary>
    [Fact]
    public void SendReportDrawsTheTickTicked()
    {
        var tag = TickOf(Read("Pages", "Cases", "Shared", "_CaseSendReportDialog.cshtml"));

        Assert.Contains("checked=\"checked\"", tag, StringComparison.Ordinal);
        Assert.DoesNotContain("checked=\"@", tag, StringComparison.Ordinal);
        Assert.DoesNotContain("asp-for", tag, StringComparison.Ordinal);
    }

    /// <summary>The Triage reply draws the tick unticked.</summary>
    [Fact]
    public void TheTriageReplyDrawsTheTickUnticked()
    {
        var tag = TickOf(Read("Pages", "Cases", "Shared", "_TriageCase.cshtml"));

        // A plain input: neither a checked attribute nor a binding to the posted value.
        Assert.DoesNotContain("checked", tag, StringComparison.Ordinal);
        Assert.DoesNotContain("asp-for", tag, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectionReplyUsesItsPostedChoiceAndOtherRepliesStayUnticked()
    {
        var tag = TickOf(Read("Pages", "Mail", "Shared", "_MessageComposer.cshtml"));
        Assert.Contains("Model.IsRejectionInstructionReply && Model.DeleteCaseCorrespondence", tag, StringComparison.Ordinal);
        Assert.DoesNotContain("asp-for", tag, StringComparison.Ordinal);
    }

    /// <summary>The one input of a surface that carries the hook.</summary>
    private static string TickOf(string markup)
    {
        Assert.Equal(1, CountOf(markup, Hook));
        var hook = markup.IndexOf(Hook, StringComparison.Ordinal);
        var start = markup.LastIndexOf("<input", hook, StringComparison.Ordinal);
        return markup[start..(markup.IndexOf("/>", hook, StringComparison.Ordinal) + 2)];
    }

    private static int CountOf(string text, string value)
    {
        var count = 0;
        for (var index = text.IndexOf(value, StringComparison.Ordinal);
             index >= 0;
             index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
        {
            count++;
        }
        return count;
    }

    private static string Read(params string[] path) => File.ReadAllText(Path.Combine(
        [RepositoryRoot.Find(), "src", "Pegasus.Web", .. path]));
}
