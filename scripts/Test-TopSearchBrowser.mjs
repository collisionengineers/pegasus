// Hermetic interaction and geometry verification for the utility bar top search
// and the folded [data-case-picker] in site.js / site.css.
// Run on demand: node scripts/Test-TopSearchBrowser.mjs [browser executable].
// No .NET host or live service is used.
import { spawn } from 'node:child_process';
import { createServer } from 'node:http';
import { readFile, readdir, mkdir, rm } from 'node:fs/promises';
import { existsSync } from 'node:fs';
import { homedir, tmpdir } from 'node:os';
import { resolve, join } from 'node:path';
import assert from 'node:assert/strict';

const root = resolve(import.meta.dirname, '..');

async function findBrowser() {
    if (process.argv[2]) { return process.argv[2]; }
    if (process.env.CHROME && existsSync(process.env.CHROME)) { return process.env.CHROME; }
    const pwCache = join(homedir(), '.cache', 'ms-playwright');
    if (existsSync(pwCache)) {
        const dirs = (await readdir(pwCache)).filter(name => name.startsWith('chromium-')).sort().reverse();
        for (const dir of dirs) {
            for (const rel of ['chrome-linux/chrome', 'chrome-linux64/chrome']) {
                const candidate = join(pwCache, dir, rel);
                if (existsSync(candidate)) { return candidate; }
            }
        }
    }
    const system = ['/usr/bin/google-chrome', '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(existsSync);
    if (system) { return system; }
    throw new Error('Supply a Chrome, Chromium or Edge executable.');
}

const browser = await findBrowser();
const profile = join(tmpdir(), `pegasus-top-search-${Date.now()}`);
await mkdir(profile, { recursive: true });

const siteCss = await readFile(join(root, 'src/Pegasus.Web/wwwroot/css/site.css'));
const siteJs = await readFile(join(root, 'src/Pegasus.Web/wwwroot/js/site.js'));

const quickRequests = [];
const delayedHolders = new Map();

function quickOptionsHtml(q) {
    if (q === 'SINGLE') {
        return `<ul id="global-search-results" class="command-results" role="listbox" aria-label="Search results" data-case-picker-list>
<li role="none"><a role="option" id="global-search-option-0" class="command-result" tabindex="-1" aria-selected="false" href="/Cases/single-1"><span class="quick-search-option__text"><strong class="mono">QDOS3100099</strong> · AB12CDE · Fixture</span><span class="status status--navy">Review</span></a></li>
<li role="none"><a role="option" id="global-search-option-all" class="command-result command-result--all" tabindex="-1" aria-selected="false" href="/Search?query=SINGLE"><span><strong>Search Cases for SINGLE</strong></span><span class="kbd" aria-hidden="true">Enter</span></a></li>
</ul>`;
    }
    const safe = q.replaceAll('&', '&amp;').replaceAll('<', '&lt;').replaceAll('>', '&gt;');
    const encoded = encodeURIComponent(q);
    return `<ul id="global-search-results" class="command-results" role="listbox" aria-label="Search results" data-case-picker-list>
<li role="none"><a role="option" id="global-search-option-0" class="command-result" tabindex="-1" aria-selected="false" href="/Cases/${encoded}-1"><span class="quick-search-option__text"><strong class="mono">${safe}-1</strong> · AB12CDE · Fixture</span><span class="status status--navy">Review</span></a></li>
<li role="none"><a role="option" id="global-search-option-1" class="command-result" tabindex="-1" aria-selected="false" href="/VehicleImages/${encoded}-img"><span class="quick-search-option__text"><strong class="mono">${safe}-01</strong> · AB12CDE</span><span class="status status--amber">Awaiting definitive instruction</span></a></li>
<li role="none"><a role="option" id="global-search-option-all" class="command-result command-result--all" tabindex="-1" aria-selected="false" href="/Search?query=${encoded}"><span><strong>Search Cases for ${safe}</strong></span><span class="kbd" aria-hidden="true">Enter</span></a></li>
</ul>`;
}

const fillOptionsHtml = `<ul class="command-results" role="listbox" data-case-picker-list>
<li role="none"><button type="button" role="option" id="fill-opt-0" class="command-result" aria-selected="false" value="QDOS3100042" data-case-picker-choice="QDOS3100042">QDOS3100042 · AB12CDE · Fixture</button></li>
</ul>`;

const commandDialogHtml = `<section class="dialog command-dialog" role="dialog" aria-modal="true" aria-labelledby="command-dialog-title">
<div class="dialog-head"><h2 id="command-dialog-title" tabindex="-1">Search Pegasus</h2><button type="button" class="dialog-close" data-dialog-close aria-label="Close dialog">X</button></div>
<div class="command-search"><input id="command-input" type="search" autocomplete="off" data-command-palette-input aria-controls="command-results" /></div>
<div id="command-results" class="command-results" role="listbox" aria-label="Search results" data-command-results>
<button type="button" class="command-result" role="option" aria-selected="false" data-route="/Cases"><span><strong>Cases</strong></span></button>
<button type="button" class="command-result" role="option" aria-selected="false" data-route="/Search?query=" data-command-fallback><span><strong>Search Cases for <span data-command-fallback-term></span></strong></span><span class="kbd" aria-hidden="true">Enter</span></button>
</div></section>`;

const pageHtml = `<!doctype html><html><head><meta charset="utf-8"><link rel="stylesheet" href="/site.css"><style>*{transition:none!important}</style></head><body>
<div class="app-shell" data-app-shell>
<header class="app-rail"><nav class="primary-nav"><a class="nav-link" href="/Cases">Cases</a></nav></header>
<div class="app-column">
<section class="utility-bar" aria-label="Utility bar">
  <form class="utility-search case-picker" role="search" method="get" action="/Search"
        data-case-picker data-case-picker-submit data-case-picker-max-length="300"
        data-case-picker-url="/Search?handler=QuickOptions">
    <label class="sr-only" for="global-search">Search Pegasus</label>
    <input id="global-search" type="search" name="query" aria-label="Search Pegasus"
           placeholder="Search cases, references or people" autocomplete="off"
           role="combobox" aria-autocomplete="list" aria-expanded="false" aria-controls="global-search-results" />
    <span class="shortcut-hint" aria-hidden="true">Ctrl K</span>
    <div id="global-search-options" class="case-picker-options" data-case-picker-options hidden></div>
  </form>
  <div class="utility-actions">
    <a id="new-case-btn" class="btn btn--primary" href="/Cases/Create">New case</a>
  </div>
</section>
<main id="main-content" class="app-main" tabindex="-1">
  <div class="content">
    <form id="legacy-form" method="get" action="/LegacySubmit">
      <div class="field case-picker" data-case-picker data-case-picker-fill data-case-picker-url="/FillOptions">
        <input id="legacy-input" name="caseReference" autocomplete="off" role="combobox" aria-autocomplete="list" aria-expanded="false" />
        <div class="case-picker-options" data-case-picker-options hidden></div>
      </div>
    </form>
    <button id="outside-btn" type="button">Outside</button>
  </div>
</main>
</div>
</div>
<div class="dialog-backdrop" data-dialog="command-dialog" data-dialog-fragment="/Notifications?handler=ShellDialog&name=command" hidden></div>
<script src="/site.js"></script>
<script>window.fixtureReady = true;</script>
</body></html>`;

const server = createServer((req, res) => {
    const parsed = new URL(req.url, 'http://127.0.0.1');
    if (parsed.pathname === '/site.css') { res.setHeader('Content-Type', 'text/css'); res.end(siteCss); return; }
    if (parsed.pathname === '/site.js') { res.setHeader('Content-Type', 'text/javascript'); res.end(siteJs); return; }
    if (parsed.pathname === '/Notifications' && parsed.searchParams.get('handler') === 'ShellDialog') {
        res.setHeader('Content-Type', 'text/html'); res.end(commandDialogHtml); return;
    }
    if (parsed.pathname === '/FillOptions') {
        res.setHeader('Content-Type', 'text/html'); res.end(fillOptionsHtml); return;
    }
    if (parsed.pathname === '/Search' && parsed.searchParams.get('handler') === 'QuickOptions') {
        const q = parsed.searchParams.get('q') || '';
        quickRequests.push(q);
        if (q === 'SLOW' || q === 'RAPID') {
            res.setHeader('Content-Type', 'text/html');
            const timer = setTimeout(() => {
                if (!res.writableEnded) { res.end(quickOptionsHtml(q)); }
            }, 350);
            req.on('close', () => clearTimeout(timer));
            delayedHolders.set(q, () => { clearTimeout(timer); if (!res.writableEnded) { res.end(quickOptionsHtml(q)); } });
            return;
        }
        res.setHeader('Content-Type', 'text/html');
        res.end(quickOptionsHtml(q));
        return;
    }
    res.setHeader('Content-Type', 'text/html');
    res.end(pageHtml);
});

await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
const origin = `http://127.0.0.1:${server.address().port}`;
const proc = spawn(browser, ['--headless=new', '--disable-gpu', '--no-first-run', '--no-sandbox', `--user-data-dir=${profile}`, '--remote-debugging-port=0', 'about:blank'], { stdio: 'ignore' });
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
let ws;

try {
    let port;
    for (let i = 0; i < 200 && !port; i++) {
        await delay(50);
        try { port = Number((await readFile(join(profile, 'DevToolsActivePort'), 'utf8')).split('\n')[0]); } catch { /* starting */ }
    }
    assert.ok(port, 'Browser started');
    const target = (await (await fetch(`http://127.0.0.1:${port}/json`)).json()).find(item => item.type === 'page');
    ws = new WebSocket(target.webSocketDebuggerUrl);
    await new Promise(resolve => ws.onopen = resolve);

    let seq = 0;
    const pending = new Map();
    const errors = [];
    ws.onmessage = event => {
        const msg = JSON.parse(event.data);
        if (msg.id) { pending.get(msg.id)?.(msg); pending.delete(msg.id); }
        if (msg.method === 'Runtime.exceptionThrown') { errors.push(msg.params.exceptionDetails); }
    };
    const send = (method, params = {}) => new Promise(resolve => {
        const id = ++seq; pending.set(id, resolve); ws.send(JSON.stringify({ id, method, params }));
    });
    await send('Page.enable');
    await send('Runtime.enable');

    const evaluate = async expression => {
        const result = await send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true, userGesture: true });
        assert.ok(!result.result?.exceptionDetails, JSON.stringify(result.result?.exceptionDetails));
        return result.result?.result?.value;
    };
    const waitFor = async (expression, message) => {
        for (let i = 0; i < 120; i++) {
            if (await evaluate(expression)) { return; }
            await delay(25);
        }
        assert.fail(message || ('Timed out waiting for: ' + expression));
    };
    const pressKey = async (key, modifiers = 0) => {
        const codeMap = { Enter: 13, ArrowDown: 40, ArrowUp: 38, Escape: 27, Tab: 9, k: 75 };
        const down = {
            type: key === 'Enter' ? 'keyDown' : 'rawKeyDown',
            key,
            code: key === 'k' ? 'KeyK' : key,
            windowsVirtualKeyCode: codeMap[key] || 0,
            modifiers
        };
        if (key === 'Enter') {
            down.text = '\r';
            down.unmodifiedText = '\r';
        }
        await send('Input.dispatchKeyEvent', down);
        await send('Input.dispatchKeyEvent', { type: 'keyUp', key, code: down.code, windowsVirtualKeyCode: codeMap[key] || 0, modifiers });
    };
    let navCount = 0;
    const loadFixture = async () => {
        const marker = `run=${++navCount}`;
        await send('Page.navigate', { url: `${origin}/?${marker}` });
        await waitFor(`location.search.includes('${marker}') && window.fixtureReady === true`, 'Fixture loaded');
    };
    const setInputValue = async (selector, value) => {
        await evaluate(`(function () {
            var el = document.querySelector(${JSON.stringify(selector)});
            el.focus();
            el.value = ${JSON.stringify(value)};
            el.dispatchEvent(new Event('input', { bubbles: true }));
        })()`);
    };

    await send('Emulation.setDeviceMetricsOverride', { width: 1580, height: 1000, deviceScaleFactor: 1, mobile: false });

    // 1. Unhighlighted Enter BEFORE suggestions arrive -> submits /Search?query=QDOS31 (no palette).
    await loadFixture();
    await setInputValue('#global-search', 'QDOS31');
    await pressKey('Enter');
    await waitFor(`location.pathname === '/Search' && location.search === '?query=QDOS31'`, 'Unhighlighted Enter before reply submits /Search');

    // 2. Unhighlighted Enter AFTER suggestions arrive -> submits /Search?query=QDOS31.
    await loadFixture();
    await setInputValue('#global-search', 'QDOS31');
    await waitFor(`!document.querySelector('#global-search-options').hidden`, 'Suggestions appeared');
    await pressKey('Enter');
    await waitFor(`location.pathname === '/Search' && location.search === '?query=QDOS31'`, 'Unhighlighted Enter after reply submits /Search');

    // 3. Single matching Case + unhighlighted Enter -> still submits /Search?query=SINGLE.
    await loadFixture();
    await setInputValue('#global-search', 'SINGLE');
    await waitFor(`document.querySelectorAll('#global-search-results [role="option"]').length === 2`, 'Single match + footer shown');
    await pressKey('Enter');
    await waitFor(`location.pathname === '/Search' && location.search === '?query=SINGLE'`, 'Single match Enter goes to /Search');

    // 4. Highlighted Enter (ArrowDown then Enter) -> follows the highlighted record link.
    await loadFixture();
    await setInputValue('#global-search', 'QDOS31');
    await waitFor(`!document.querySelector('#global-search-options').hidden`, 'Suggestions shown for ArrowDown');
    await pressKey('ArrowDown');
    const selectedId = await evaluate(`document.querySelector('#global-search').getAttribute('aria-activedescendant')`);
    assert.equal(selectedId, 'global-search-option-0', 'First ArrowDown highlights option 0');
    await pressKey('Enter');
    await waitFor(`location.pathname === '/Cases/QDOS31-1'`, 'Highlighted Enter follows record link');

    // 5. ArrowUp from unselected (-1) selects the LAST item (footer), not penultimate.
    await loadFixture();
    await setInputValue('#global-search', 'QDOS31');
    await waitFor(`!document.querySelector('#global-search-options').hidden`, 'Suggestions shown for ArrowUp');
    await pressKey('ArrowUp');
    const upSelectedId = await evaluate(`document.querySelector('#global-search').getAttribute('aria-activedescendant')`);
    assert.equal(upSelectedId, 'global-search-option-all', 'ArrowUp from -1 selects footer');

    // 6. H1: Edit after highlighting -> immediately clears stale options & selection; Enter submits NEW query.
    await loadFixture();
    await setInputValue('#global-search', 'AB');
    await waitFor(`!document.querySelector('#global-search-options').hidden`, 'AB suggestions shown');
    await pressKey('ArrowDown');
    assert.equal(await evaluate(`document.querySelector('#global-search').getAttribute('aria-activedescendant')`), 'global-search-option-0');
    await setInputValue('#global-search', 'XY');
    assert.equal(await evaluate(`document.querySelector('#global-search-options').hidden`), true, 'Options cleared immediately on edit');
    assert.equal(await evaluate(`document.querySelector('#global-search').getAttribute('aria-activedescendant')`), null, 'Active descendant cleared on edit');
    await pressKey('Enter');
    await waitFor(`location.pathname === '/Search' && location.search === '?query=XY'`, 'Enter after edit submits XY, never stale AB');

    // 7. H1 delayed reply: SLOW in flight, edit to Z (below min length) -> SLOW reply must never install.
    await loadFixture();
    await setInputValue('#global-search', 'SLOW');
    await waitFor(`true`);
    await delay(230); // SLOW request is now in flight
    await setInputValue('#global-search', 'Z');
    await delay(400); // Past SLOW response time
    assert.equal(await evaluate(`document.querySelector('#global-search-options').hidden`), true, 'Aborted SLOW reply must not install');

    // 8. M1 rapid ArrowDown inside 200 ms debounce: consumes timer, reuses in-flight request (1 fetch total).
    await loadFixture();
    quickRequests.length = 0;
    await setInputValue('#global-search', 'RAPID');
    await delay(50);
    await pressKey('ArrowDown'); // immediate search
    await delay(30);
    await pressKey('ArrowDown'); // should reuse in-flight RAPID request
    await waitFor(`!document.querySelector('#global-search-options').hidden`, 'RAPID reply arrived');
    await delay(250); // past original 200 ms timer
    assert.equal(quickRequests.filter(q => q === 'RAPID').length, 1, 'Rapid ArrowDown must send only one request for RAPID');

    // 9. L2 client max-length 300: 301 chars sends zero requests.
    await loadFixture();
    quickRequests.length = 0;
    await setInputValue('#global-search', 'A'.repeat(301));
    await delay(260);
    assert.equal(quickRequests.length, 0, '301-character query sends no suggestion request');

    // 10. M2 Tab skips tabindex="-1" links, moves to New case and closes popover; ARIA listbox wired.
    await loadFixture();
    await setInputValue('#global-search', 'QDOS31');
    await waitFor(`!document.querySelector('#global-search-options').hidden`, 'Suggestions shown for Tab');
    const aria = await evaluate(`(function () {
        var input = document.querySelector('#global-search');
        var list = document.getElementById(input.getAttribute('aria-controls'));
        return {
            role: list && list.getAttribute('role'),
            label: list && list.getAttribute('aria-label'),
            tabindexes: Array.from(list.querySelectorAll('[role="option"]')).map(a => a.getAttribute('tabindex'))
        };
    })()`);
    assert.equal(aria.role, 'listbox');
    assert.equal(aria.label, 'Search results');
    assert.deepEqual(aria.tabindexes, ['-1', '-1', '-1']);
    await pressKey('Tab');
    await waitFor(`document.activeElement && document.activeElement.id === 'new-case-btn'`, 'Tab moves directly to New case');
    assert.equal(await evaluate(`document.querySelector('#global-search-options').hidden`), true, 'Tab closes popover');

    // 11. Escape closes open popover while preserving text and focus.
    await loadFixture();
    await setInputValue('#global-search', 'QDOS31');
    await waitFor(`!document.querySelector('#global-search-options').hidden`, 'Suggestions shown for Escape');
    await pressKey('Escape');
    assert.equal(await evaluate(`document.querySelector('#global-search-options').hidden`), true, 'Escape closes popover');
    assert.equal(await evaluate(`document.querySelector('#global-search').value`), 'QDOS31', 'Escape preserves typed text');
    assert.equal(await evaluate(`document.activeElement.id`), 'global-search', 'Escape keeps focus in input');

    // 12. Outside click closes popover.
    await setInputValue('#global-search', 'QDOS31');
    await waitFor(`!document.querySelector('#global-search-options').hidden`, 'Suggestions shown for outside click');
    await evaluate(`document.querySelector('#outside-btn').click()`);
    assert.equal(await evaluate(`document.querySelector('#global-search-options').hidden`), true, 'Outside click closes popover');

    // 13. Ctrl K from inside #global-search opens command palette, Escape closes and restores focus.
    await evaluate(`document.querySelector('#global-search').focus()`);
    await pressKey('k', 2); // Ctrl = 2
    await waitFor(`!document.querySelector('[data-dialog="command-dialog"]').hidden`, 'Ctrl K opens command palette');
    await pressKey('Escape');
    await waitFor(`document.querySelector('[data-dialog="command-dialog"]').hidden`, 'Escape closes command palette');
    assert.equal(await evaluate(`document.activeElement.id`), 'global-search', 'Escape from palette returns focus to #global-search');

    // 14. Existing [data-case-picker-fill] caller fills on Enter, never submits its form.
    await loadFixture();
    await setInputValue('#legacy-input', 'QD');
    await waitFor(`!document.querySelector('#legacy-form [data-case-picker-options]').hidden`, 'Legacy picker opened');
    await pressKey('Enter'); // unhighlighted Enter must NOT submit #legacy-form
    await delay(50);
    assert.notEqual(await evaluate(`location.pathname`), '/LegacySubmit', 'Unhighlighted Enter does not submit non-submit picker');
    await pressKey('ArrowDown');
    await pressKey('Enter');
    assert.equal(await evaluate(`document.querySelector('#legacy-input').value`), 'QDOS3100042', 'Highlighted Enter fills legacy picker');
    assert.notEqual(await evaluate(`location.pathname`), '/LegacySubmit', 'Fill option does not submit form');

    // 15. Geometry & long-term footer wrap at 1580px and 760px + distinct outline on selection.
    await loadFixture();
    const longTerm = 'CLAIMREFERENCE'.repeat(6);
    await setInputValue('#global-search', longTerm);
    await waitFor(`!document.querySelector('#global-search-options').hidden`, 'Long-term suggestions shown');
    await pressKey('ArrowDown');
    const desktop = await evaluate(`(function () {
        var bar = document.querySelector('.utility-bar').getBoundingClientRect();
        var list = document.querySelector('#global-search-results');
        var opt = document.querySelector('#global-search-option-0');
        return {
            barHeight: Math.round(bar.height),
            overflowX: list.scrollWidth > list.clientWidth + 1,
            outlineStyle: getComputedStyle(opt).outlineStyle
        };
    })()`);
    assert.equal(desktop.barHeight, 48, 'Utility bar keeps 48px height at 1580px');
    assert.equal(desktop.overflowX, false, 'Long unbroken term wraps without horizontal scroll at 1580px');
    assert.notEqual(desktop.outlineStyle, 'none', 'Selected option carries a visible outline');

    await send('Emulation.setEmulatedMedia', { features: [{ name: 'forced-colors', value: 'active' }] });
    await delay(30);
    const forcedOutline = await evaluate(`getComputedStyle(document.querySelector('#global-search-option-0')).outlineStyle`);
    assert.notEqual(forcedOutline, 'none', 'Selected option retains visible outline in forced colours');
    await send('Emulation.setEmulatedMedia', { features: [] });

    await send('Emulation.setDeviceMetricsOverride', { width: 760, height: 900, deviceScaleFactor: 1, mobile: false });
    await delay(50);
    const narrowOverflow = await evaluate(`(function () {
        var list = document.querySelector('#global-search-results');
        return list.scrollWidth > list.clientWidth + 1;
    })()`);
    assert.equal(narrowOverflow, false, 'No horizontal overflow at 760px');

    assert.deepEqual(errors, [], 'Zero uncaught browser exceptions');
    console.log('Test-TopSearchBrowser: all 16 interaction, forced-colours and geometry checks passed.');
} finally {
    try { ws?.close(); } catch { /* ignore */ }
    const exited = new Promise(resolve => proc.once('exit', resolve));
    try { proc.kill('SIGKILL'); } catch { /* ignore */ }
    await Promise.race([exited, delay(1000)]);
    server.close();
    try { await rm(profile, { recursive: true, force: true, maxRetries: 5, retryDelay: 50 }); } catch { /* ignore */ }
}
