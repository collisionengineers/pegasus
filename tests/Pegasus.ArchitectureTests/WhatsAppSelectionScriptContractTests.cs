using System.Diagnostics;

namespace Pegasus.ArchitectureTests;

/// <summary>
/// 09a: in the WhatsApp viewer, the bulk selection bar counts the checked
/// selectable units (each album counts as one tick), while Link to Case still
/// submits every underlying message id of every selected message and album.
/// </summary>
public sealed class WhatsAppSelectionScriptContractTests
{
    private const string SelectionHarness = """
        const fs = require('node:fs');
        const vm = require('node:vm');
        const assert = require('node:assert/strict');

        const scriptPath = process.argv[1];
        const source = fs.readFileSync(scriptPath, 'utf8');

        function makeClassList() {
          const set = new Set();
          return {
            toggle(name, force) {
              if (force === undefined) {
                if (set.has(name)) { set.delete(name); return false; }
                set.add(name); return true;
              }
              if (force) set.add(name); else set.delete(name);
              return Boolean(force);
            },
            contains(name) { return set.has(name); }
          };
        }

        function makeEl(attrs, opts) {
          const el = {
            attrs: new Map(Object.entries(attrs || {})),
            dataset: Object.assign({}, (opts && opts.dataset) || {}),
            classList: makeClassList(),
            children: [],
            hidden: Boolean(opts && opts.hidden),
            disabled: Boolean(opts && opts.disabled),
            checked: Boolean(opts && opts.checked),
            textContent: (opts && opts.textContent) || '',
            set innerHTML(v) { if (v === '') this.children = []; },
            get innerHTML() { return ''; },
            setAttribute(k, v) { this.attrs.set(k, String(v)); },
            getAttribute(k) { return this.attrs.has(k) ? this.attrs.get(k) : null; },
            appendChild(child) { this.children.push(child); return child; },
            matches(sel) {
              if (sel === '[data-wa-msg-tick]') return this.attrs.has('data-wa-msg-tick');
              if (sel === '[data-wa-msg-tick]:checked') return this.attrs.has('data-wa-msg-tick') && this.checked;
              if (sel === '[data-wa-select-toggle]') return this.attrs.has('data-wa-select-toggle');
              if (sel === '[data-wa-prepare-link]') return this.attrs.has('data-wa-prepare-link');
              if (sel === '[data-wa-clear-selection]') return this.attrs.has('data-wa-clear-selection');
              return false;
            },
            closest(sel) {
              if (sel === '.wa-msg') return (opts && opts.row) || null;
              return this.matches(sel) ? this : null;
            },
            querySelector(sel) { return (opts && opts.childrenBySel && opts.childrenBySel[sel]) || null; }
          };
          return el;
        }

        const rowSingle = makeEl({});
        const rowAlbum = makeEl({});
        const tickSingle = makeEl({ 'data-wa-msg-tick': 'msg-1' }, { dataset: { waMsgTick: 'msg-1' }, row: rowSingle });
        const tickAlbum = makeEl(
          { 'data-wa-msg-tick': 'alb-1', 'data-wa-album-ids': 'alb-1,alb-2' },
          { dataset: { waMsgTick: 'alb-1', waAlbumIds: 'alb-1,alb-2' }, row: rowAlbum }
        );
        const ticks = [tickSingle, tickAlbum];

        const countEl = makeEl({ 'data-wa-selected-count': '' }, { dataset: { waEmptyHint: 'Tick messages to link to a Case' } });
        const linkBtn = makeEl({ 'data-wa-prepare-link': '' }, { disabled: true });
        const clearBtn = makeEl({ 'data-wa-clear-selection': '' });
        const toggleBtn = makeEl({ 'data-wa-select-toggle': '' });
        const pane = makeEl({ 'data-wa-thread-pane': '' });
        const bar = makeEl(
          { 'data-wa-bulk-bar': '' },
          { hidden: true, childrenBySel: { '[data-wa-selected-count]': countEl, '[data-wa-prepare-link]': linkBtn } }
        );
        const inputsHost = makeEl({ 'data-wa-selected-inputs': '' });

        const listeners = new Map();
        const document = {
          readyState: 'complete',
          addEventListener(type, fn) {
            if (!listeners.has(type)) listeners.set(type, []);
            listeners.get(type).push(fn);
          },
          querySelector(sel) {
            if (sel === '[data-wa-thread-pane]') return pane;
            if (sel === '[data-wa-bulk-bar]') return bar;
            if (sel === '[data-wa-select-toggle]') return toggleBtn;
            return null;
          },
          querySelectorAll(sel) {
            if (sel === '[data-wa-msg-tick]') return ticks;
            if (sel === '[data-wa-msg-tick]:checked') return ticks.filter((cb) => cb.checked);
            if (sel === '[data-wa-selected-inputs]') return [inputsHost];
            return [];
          },
          createElement(tag) { return { tagName: tag, type: '', name: '', value: '' }; }
        };

        const window = {
          addEventListener() {},
          location: { href: 'https://pegasus.test/WhatsApp' }
        };

        vm.runInNewContext(source, { document, window, URL, Map, Set, Array, Number, String, Boolean, JSON, queueMicrotask, setTimeout, clearTimeout });

        function dispatch(type, target) {
          for (const fn of (listeners.get(type) || [])) {
            fn({ target, preventDefault() {} });
          }
        }

        // Initial state: bar hidden, empty hint, link disabled.
        assert.equal(bar.hidden, true);
        assert.equal(countEl.textContent, 'Tick messages to link to a Case');
        assert.equal(linkBtn.disabled, true);

        // Open select mode explicitly.
        dispatch('click', toggleBtn);
        assert.equal(bar.hidden, false);
        assert.equal(toggleBtn.getAttribute('aria-pressed'), 'true');
        assert.equal(countEl.textContent, 'Tick messages to link to a Case');
        assert.equal(linkBtn.disabled, true);

        // Tick 1 standalone message -> "1 selected".
        tickSingle.checked = true;
        dispatch('change', tickSingle);
        assert.equal(countEl.textContent, '1 selected');
        assert.equal(linkBtn.disabled, false);
        assert.equal(rowSingle.classList.contains('is-checked'), true);

        // Tick 1 two-photo album -> "2 selected" (not 3), while prepare-link submits all 3 message IDs.
        tickAlbum.checked = true;
        dispatch('change', tickAlbum);
        assert.equal(countEl.textContent, '2 selected');
        assert.equal(linkBtn.disabled, false);
        assert.equal(rowAlbum.classList.contains('is-checked'), true);
        dispatch('click', linkBtn);
        assert.deepEqual(inputsHost.children.map((i) => i.value), ['msg-1', 'alb-1', 'alb-2']);
        assert.ok(inputsHost.children.every((i) => i.type === 'hidden' && i.name === 'messageIds'));

        // Deselect the standalone message -> "1 selected", prepare-link submits both album message IDs.
        tickSingle.checked = false;
        dispatch('change', tickSingle);
        assert.equal(countEl.textContent, '1 selected');
        assert.equal(rowSingle.classList.contains('is-checked'), false);
        assert.equal(linkBtn.disabled, false);
        dispatch('click', linkBtn);
        assert.deepEqual(inputsHost.children.map((i) => i.value), ['alb-1', 'alb-2']);

        // Deselect the album -> back to empty hint and disabled button, bar stays open while select mode is explicit.
        tickAlbum.checked = false;
        dispatch('change', tickAlbum);
        assert.equal(bar.hidden, false);
        assert.equal(countEl.textContent, 'Tick messages to link to a Case');
        assert.equal(linkBtn.disabled, true);

        // Re-tick both, then Clear -> ticks unchecked, bar hidden, empty hint, disabled, 0 submitted IDs.
        tickSingle.checked = true;
        tickAlbum.checked = true;
        dispatch('change', tickAlbum);
        assert.equal(countEl.textContent, '2 selected');
        dispatch('click', clearBtn);
        assert.equal(tickSingle.checked, false);
        assert.equal(tickAlbum.checked, false);
        assert.equal(bar.hidden, true);
        assert.equal(toggleBtn.getAttribute('aria-pressed'), 'false');
        assert.equal(countEl.textContent, 'Tick messages to link to a Case');
        assert.equal(linkBtn.disabled, true);
        dispatch('click', linkBtn);
        assert.deepEqual(inputsHost.children, []);
        """;

    [Fact]
    public void BulkBarCountsCheckedUnitsAndSubmissionKeepsEveryUnderlyingAlbumMessageId()
    {
        var script = File.ReadAllText(ScriptPath());
        var markup = File.ReadAllText(Path.Combine(
            RepositoryRoot.Find(), "src", "Pegasus.Web", "Pages", "WhatsApp", "Index.cshtml"));

        Assert.Contains("const selectedCount = checkedBoxes.length;", script, StringComparison.Ordinal);
        Assert.Contains("`${selectedCount} selected`", script, StringComparison.Ordinal);
        Assert.DoesNotContain("`${selectedIds.length} selected`", script, StringComparison.Ordinal);
        Assert.Contains("const album = cb.dataset.waAlbumIds;", script, StringComparison.Ordinal);
        Assert.Contains("data-wa-album-ids=\"@albumIds\"", markup, StringComparison.Ordinal);
    }

    [Fact]
    public void WhatsappScriptCountsOneMessageAndTwoPhotoAlbumAsTwoWhileSubmittingThreeMessageIds()
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "node",
            WorkingDirectory = RepositoryRoot.Find(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-e");
        startInfo.ArgumentList.Add(SelectionHarness);
        startInfo.ArgumentList.Add(ScriptPath());

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start node.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        var output = stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult();

        if (process.ExitCode != 0)
        {
            Assert.Fail($"node harness failed ({process.ExitCode}): {output}");
        }
    }

    private static string ScriptPath() => Path.Combine(
        RepositoryRoot.Find(), "src", "Pegasus.Web", "wwwroot", "js", "whatsapp.js");
}
