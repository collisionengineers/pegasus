namespace Pegasus.ArchitectureTests;

/// <summary>
/// 09a: in the WhatsApp viewer, the bulk selection bar counts the checked
/// selectable units (each album counts as one tick), while Link to Case still
/// expands every album's underlying message ids into hidden <c>messageIds</c>
/// inputs, and deselecting or clearing updates the bar.
/// </summary>
public sealed class WhatsAppSelectionScriptContractTests
{
    [Fact]
    public void BulkBarCountsCheckedSelectableUnitsAndResetsOnDeselectAndClear()
    {
        var script = Script("whatsapp.js");
        var update = FunctionBody(script, "  function updateSelectionUi() {", "  }");

        Assert.Contains("const checkedBoxes = Array.from(document.querySelectorAll('[data-wa-msg-tick]:checked'));", update, StringComparison.Ordinal);
        Assert.Contains("const selectedCount = checkedBoxes.length;", update, StringComparison.Ordinal);
        Assert.Contains("countEl.textContent = selectedCount === 0", update, StringComparison.Ordinal);
        Assert.Contains("? (countEl.dataset.waEmptyHint || '')", update, StringComparison.Ordinal);
        Assert.Contains(": `${selectedCount} selected`;", update, StringComparison.Ordinal);
        Assert.DoesNotContain("`${selectedIds.length} selected`", update, StringComparison.Ordinal);
        Assert.Contains("linkBtn.disabled = selectedIds.length === 0;", update, StringComparison.Ordinal);

        Assert.Contains("if (t.matches('[data-wa-msg-tick]')) {\n      updateSelectionUi();", script, StringComparison.Ordinal);
        var clear = script.IndexOf("if (t.closest('[data-wa-clear-selection]')) {", StringComparison.Ordinal);
        var clearEnd = script.IndexOf("return;\n    }", clear, StringComparison.Ordinal);
        Assert.True(clear >= 0 && clearEnd > clear, "whatsapp.js must handle [data-wa-clear-selection].");
        var clearBlock = script[clear..clearEnd];
        Assert.Contains("selectModeExplicit = false;", clearBlock, StringComparison.Ordinal);
        Assert.Contains("document.querySelectorAll('[data-wa-msg-tick]:checked').forEach((cb) => { cb.checked = false; });", clearBlock, StringComparison.Ordinal);
        Assert.Contains("updateSelectionUi();", clearBlock, StringComparison.Ordinal);
    }

    [Fact]
    public void PrepareLinkExpandsEveryAlbumIdIntoHiddenMessageIdInputs()
    {
        var script = Script("whatsapp.js");
        var collect = FunctionBody(script, "  function collectSelectedIds() {", "  }");
        var prepareStart = script.IndexOf("if (t.closest('[data-wa-prepare-link]')) {", StringComparison.Ordinal);
        var prepareEnd = script.IndexOf("return;\n    }", prepareStart, StringComparison.Ordinal);
        Assert.True(prepareStart >= 0 && prepareEnd > prepareStart, "whatsapp.js must handle [data-wa-prepare-link].");
        var prepare = script[prepareStart..prepareEnd];

        Assert.Contains("document.querySelectorAll('[data-wa-msg-tick]:checked').forEach((cb) => {", collect, StringComparison.Ordinal);
        Assert.Contains("const album = cb.dataset.waAlbumIds;", collect, StringComparison.Ordinal);
        Assert.Contains("album.split(',').forEach((id) => {", collect, StringComparison.Ordinal);
        Assert.Contains("else if (cb.dataset.waMsgTick)", collect, StringComparison.Ordinal);

        Assert.Contains("const ids = collectSelectedIds();", prepare, StringComparison.Ordinal);
        Assert.Contains("document.querySelectorAll('[data-wa-selected-inputs]').forEach((host) => {", prepare, StringComparison.Ordinal);
        Assert.Contains("inp.type = 'hidden';", prepare, StringComparison.Ordinal);
        Assert.Contains("inp.name = 'messageIds';", prepare, StringComparison.Ordinal);
        Assert.Contains("inp.value = id;", prepare, StringComparison.Ordinal);

        var markup = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "Pages", "WhatsApp", "Index.cshtml"));
        Assert.Contains("data-wa-msg-tick=\"@msg.MessageId\"", markup, StringComparison.Ordinal);
        Assert.Contains("data-wa-album-ids=\"@albumIds\"", markup, StringComparison.Ordinal);
        Assert.Contains("data-wa-selected-count", markup, StringComparison.Ordinal);
        Assert.Contains("data-wa-prepare-link", markup, StringComparison.Ordinal);
        Assert.Contains("data-wa-clear-selection", markup, StringComparison.Ordinal);
    }

    [Fact]
    public void CaseFeedBulkBarUpdatesReadyFilesCountLineWithV63Wording()
    {
        var script = Script("whatsapp.js");
        var update = FunctionBody(script, "  function updateSelectionUi() {", "  }");

        Assert.Contains("const readyEl = bar.querySelector('[data-wa-ready-count]');", update, StringComparison.Ordinal);
        Assert.Contains("const readyCount = checkedBoxes.filter((cb) => cb.dataset.waMsgReady === 'true').length;", update, StringComparison.Ordinal);
        Assert.Contains("const template = selectedCount === 1", update, StringComparison.Ordinal);
        Assert.Contains("? (readyEl.dataset.waReadyOne || '')", update, StringComparison.Ordinal);
        Assert.Contains(": (readyEl.dataset.waReadyMany || '');", update, StringComparison.Ordinal);
        Assert.Contains(".replace('{ready}', String(readyCount))", update, StringComparison.Ordinal);
        Assert.Contains(".replace('{selected}', String(selectedCount));", update, StringComparison.Ordinal);
        Assert.Contains("readyEl.textContent = readyEl.dataset.waReadyNone || '';", update, StringComparison.Ordinal);

        var toggleStart = script.IndexOf("if (t.closest('[data-wa-select-toggle]')) {", StringComparison.Ordinal);
        var toggleEnd = script.IndexOf("return;\n    }", toggleStart, StringComparison.Ordinal);
        Assert.True(toggleStart >= 0 && toggleEnd > toggleStart, "whatsapp.js must handle [data-wa-select-toggle].");
        Assert.Contains(
            "document.querySelectorAll('[data-wa-bulk-bar] [name=\"fileReadyMedia\"]:checked').forEach((cb) => { cb.checked = false; });",
            script[toggleStart..toggleEnd],
            StringComparison.Ordinal);

        var clearStart = script.IndexOf("if (t.closest('[data-wa-clear-selection]')) {", StringComparison.Ordinal);
        var clearEnd = script.IndexOf("return;\n    }", clearStart, StringComparison.Ordinal);
        Assert.True(clearStart >= 0 && clearEnd > clearStart, "whatsapp.js must handle [data-wa-clear-selection].");
        Assert.Contains(
            "document.querySelectorAll('[data-wa-bulk-bar] [name=\"fileReadyMedia\"]:checked').forEach((cb) => { cb.checked = false; });",
            script[clearStart..clearEnd],
            StringComparison.Ordinal);

        var caseMarkup = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "Pages", "Cases", "Shared", "_CaseWhatsApp.cshtml"));
        Assert.Contains("data-wa-ready-count", caseMarkup, StringComparison.Ordinal);
        Assert.Contains("data-wa-ready-none=\"@Wa.NoSelectedMessageReadyToFile\"", caseMarkup, StringComparison.Ordinal);
        Assert.Contains("data-wa-ready-one=\"@Wa.ReadyFilesSelectionSingleTemplate\"", caseMarkup, StringComparison.Ordinal);
        Assert.Contains("data-wa-ready-many=\"@Wa.ReadyFilesSelectionPluralTemplate\"", caseMarkup, StringComparison.Ordinal);
        Assert.Contains("data-wa-msg-ready=\"@(readyToFile ? \"true\" : \"false\")\"", caseMarkup, StringComparison.Ordinal);
    }

    [Fact]
    public void WhatsAppViewerBulkMarkFileAndInlineActionModalsFollowV64Contract()
    {
        var script = Script("whatsapp.js");
        var update = FunctionBody(script, "  function updateSelectionUi() {", "  }");

        Assert.Contains("const fileBtn = bar.querySelector('[data-wa-prepare-file]');", update, StringComparison.Ordinal);
        Assert.Contains("const anyLinkedMedia = checkedBoxes.some((cb) => !!cb.dataset.waFileMeta);", update, StringComparison.Ordinal);
        Assert.Contains("fileBtn.disabled = selectedIds.length === 0 || !anyLinkedMedia;", update, StringComparison.Ordinal);
        Assert.Contains("bar.querySelectorAll('[data-wa-bulk-mark]').forEach((btn) => {", update, StringComparison.Ordinal);
        Assert.Contains("if (t.closest('[data-wa-bulk-mark]')) {\n      fillSelectedInputs(collectSelectedIds());", script, StringComparison.Ordinal);
        Assert.Contains("if (t.closest('[data-wa-prepare-file]')) {", script, StringComparison.Ordinal);
        Assert.Contains("const msgFileBtn = t.closest('[data-wa-msg-file]');", script, StringComparison.Ordinal);
        Assert.Contains("if (t.matches('[data-wa-file-case-select]')) {\n      renderFileModalForCase(t.value);", script, StringComparison.Ordinal);
        Assert.Contains("const chaseBtn = t.closest('[data-wa-chase-open]');", script, StringComparison.Ordinal);
        Assert.Contains("const queryBtn = t.closest('[data-wa-query-open]');", script, StringComparison.Ordinal);

        var markup = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "Pages", "WhatsApp", "Index.cshtml"));
        Assert.Contains("data-wa-bulk-mark=\"NoCaseNeeded\"", markup, StringComparison.Ordinal);
        Assert.Contains("data-wa-bulk-mark=\"PrePegasusCase\"", markup, StringComparison.Ordinal);
        Assert.Contains("data-wa-prepare-file", markup, StringComparison.Ordinal);
        Assert.Contains("data-wa-triage-pill=\"@decision\"", markup, StringComparison.Ordinal);
        Assert.Contains("data-wa-msg-file=\"@msg.MessageId\"", markup, StringComparison.Ordinal);
        Assert.Contains("data-wa-chase-open=\"@msg.MessageId\"", markup, StringComparison.Ordinal);
        Assert.Contains("data-wa-query-open=\"@msg.MessageId\"", markup, StringComparison.Ordinal);
        Assert.Contains("data-wa-retry-file", markup, StringComparison.Ordinal);
        Assert.Contains("id=\"wa-file-case-dialog\"", markup, StringComparison.Ordinal);
        Assert.Contains("id=\"wa-chase-dialog\"", markup, StringComparison.Ordinal);
        Assert.Contains("id=\"wa-query-dialog\"", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"fileReadyMedia\"", markup, StringComparison.Ordinal);
    }

    [Fact]
    public void ReopeningAnotherMessageClearsOnlyTheOldActionFailure()
    {
        var script = Script("whatsapp.js");
        foreach (var marker in new[] { "const chaseBtn =", "const queryBtn =" })
        {
            var start = script.IndexOf(marker, StringComparison.Ordinal);
            var end = script.IndexOf("return;", start, StringComparison.Ordinal);
            Assert.True(start >= 0 && end > start);
            var explicitOpen = script[start..end];
            Assert.Contains("dialog.querySelector('[data-wa-action-failure]')?.remove();", explicitOpen, StringComparison.Ordinal);
        }
        Assert.Equal(2, script.Split("dialog.querySelector('[data-wa-action-failure]')?.remove();", StringSplitOptions.None).Length - 1);
        var markup = File.ReadAllText(Path.Combine(RepositoryRoot.Find(), "src", "Pegasus.Web", "Pages", "WhatsApp", "Index.cshtml"));
        Assert.Contains("role=\"alert\" data-wa-action-failure>@chaseFailure.Error", markup, StringComparison.Ordinal);
        Assert.Contains("role=\"alert\" data-wa-action-failure>@queryFailure.Error", markup, StringComparison.Ordinal);
        Assert.Contains("data-dialog-open-on-load=", markup, StringComparison.Ordinal);
    }

    [Fact]
    public void TheBulkBarsSendToImageIntakeFollowsTheSelectionLikeTheMarkButtons()
    {
        var script = Script("whatsapp.js");
        var update = FunctionBody(script, "  function updateSelectionUi() {", "  }");

        Assert.Contains("bar.querySelectorAll('[data-wa-bulk-send]').forEach((btn) => {\n        btn.disabled = selectedIds.length === 0;", update, StringComparison.Ordinal);
        Assert.Contains("if (t.closest('[data-wa-bulk-send]')) {\n      fillSelectedInputs(collectSelectedIds());", script, StringComparison.Ordinal);

        var markup = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "Pages", "WhatsApp", "Index.cshtml"));
        Assert.Contains("asp-page-handler=\"SendToImageIntake\"", markup, StringComparison.Ordinal);
        Assert.Contains("data-wa-bulk-send data-busy-label=\"@OperatorLabels.Busy.Sending\" disabled>@Wa.SendToImageIntake</button>", markup, StringComparison.Ordinal);
    }

    private static string FunctionBody(string script, string header, string closing)
    {
        var start = script.IndexOf(header, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing expected function header: {header}");
        var end = script.IndexOf("\n" + closing + "\n", start, StringComparison.Ordinal);
        Assert.True(end > start, $"Missing expected closing brace for: {header}");
        return script[start..end];
    }

    private static string Script(string name) => File.ReadAllText(Path.Combine(
        RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", name)).Replace("\r\n", "\n", StringComparison.Ordinal);
}
