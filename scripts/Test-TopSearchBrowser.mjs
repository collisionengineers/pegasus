// Hermetic interaction and geometry verification for the utility bar top search,
// the command palette and the folded [data-case-picker] in site.js / site.css.
// Usage: node scripts/Test-TopSearchBrowser.mjs [absolute-path-to-browser]
//        or CHROME in the environment.
// On demand, not in CI; makes no request beyond its own local server.
// Evidence is written under artifacts/top-search/browser/.
import { spawn } from 'node:child_process';
import { createServer } from 'node:http';
import { readFile, readdir, mkdir, writeFile, rm } from 'node:fs/promises';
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
    const system = [
        join(process.env.ProgramFiles || '', 'Google/Chrome/Application/chrome.exe'),
        join(process.env['ProgramFiles(x86)'] || '', 'Microsoft/Edge/Application/msedge.exe'),
        '/usr/bin/google-chrome', '/usr/bin/chromium', '/usr/bin/chromium-browser'
    ].find(existsSync);
    if (system) { return system; }
    throw new Error('Supply a Chrome, Chromium or Edge executable.');
}

const browser = await findBrowser();
const output = join(root, 'artifacts/top-search/browser', new Date().toISOString().replaceAll(/[:.]/g, '-'));
await mkdir(output, { recursive: true });
const profile = join(tmpdir(), `pegasus-top-search-${Date.now()}`);
await mkdir(profile, { recursive: true });

const siteCss = await readFile(join(root, 'src/Pegasus.Web/wwwroot/css/site.css'));
const siteJs = await readFile(join(root, 'src/Pegasus.Web/wwwroot/js/site.js'));

const spriteSvg = '<svg xmlns="http://www.w3.org/2000/svg"><symbol id="icon-search" viewBox="0 0 24 24"><circle cx="11" cy="11" r="8"/><path d="m21 21-4.3-4.3"/></symbol></svg>';

const quickRequests = [];
const heldReplies = new Map();
const arrivalWaiters = new Map();

function notifyArrival(q) {
    const waiters = arrivalWaiters.get(q);
    if (waiters) {
        arrivalWaiters.delete(q);
        waiters.forEach(fn => fn());
    }
}

function waitForArrival(q) {
    if (heldReplies.has(q)) { return Promise.resolve(); }
    return new Promise(resolve => {
        const list = arrivalWaiters.get(q) || [];
        list.push(resolve);
        arrivalWaiters.set(q, list);
    });
}

function releaseHeld(q) {
    const release = heldReplies.get(q);
    if (release) {
        heldReplies.delete(q);
        release();
    }
}

function quickOptionsHtml(q) {
    const safe = q.replaceAll('&', '&amp;').replaceAll('<', '&lt;').replaceAll('>', '&gt;');
    const encoded = encodeURIComponent(q);
    const footer = `<li role="none"><a role="option" id="global-search-option-all" class="command-result command-result--all" tabindex="-1" aria-selected="false" href="/Search?query=${encoded}"><svg class="icon" aria-hidden="true"><use href="/sprite.svg#icon-search" /></svg><span><strong>Search Cases for ${safe}</strong></span><span class="kbd" aria-hidden="true">Enter</span></a></li>`;
    if (q === 'SINGLE') {
        return `<ul id="global-search-results" class="command-results" role="listbox" aria-label="Search results" data-case-picker-list>
<li role="none"><a role="option" id="global-search-option-0" class="command-result" tabindex="-1" aria-selected="false" href="/Cases/single-1"><span class="quick-search-option__text"><strong class="mono">QDOS3100099</strong> · AB12CDE · Fixture</span><span class="status status--navy">Review</span></a></li>
${footer}
</ul>`;
    }
    return `<ul id="global-search-results" class="command-results" role="listbox" aria-label="Search results" data-case-picker-list>
<li role="none"><a role="option" id="global-search-option-0" class="command-result" tabindex="-1" aria-selected="false" href="/Cases/${encoded}-1"><span class="quick-search-option__text"><strong class="mono">${safe}-1</strong> · AB12CDE · Fixture</span><span class="status status--navy">Review</span></a></li>
<li role="none"><a role="option" id="global-search-option-1" class="command-result" tabindex="-1" aria-selected="false" href="/VehicleImages/${encoded}-img"><span class="quick-search-option__text"><strong class="mono">${safe}-01</strong> · AB12CDE</span><span class="status status--amber">Awaiting definitive instruction</span></a></li>
${footer}
</ul>`;
}

function fillOptionsHtml(q) {
    const safe = (q || 'QD').replaceAll('&', '&amp;').replaceAll('<', '&lt;').replaceAll('>', '&gt;');
    return `<ul class="command-results" role="listbox" data-case-picker-list>
<li role="none"><button type="button" role="option" id="fill-opt-0" class="command-result" aria-selected="false" value="${safe}-1" data-case-picker-choice="${safe}-1">${safe}-1 · AB12CDE · First</button></li>
<li role="none"><button type="button" role="option" id="fill-opt-1" class="command-result" aria-selected="false" value="${safe}-2" data-case-picker-choice="${safe}-2">${safe}-2 · CD34EFG · Second</button></li>
<li role="none"><button type="button" role="option" id="fill-opt-2" class="command-result" aria-selected="false" value="${safe}-3" data-case-picker-choice="${safe}-3">${safe}-3 · EF56HIJ · Third</button></li>
</ul>`;
}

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
    <svg class="icon" aria-hidden="true"><use href="/sprite.svg#icon-search" /></svg>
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
    <span id="forced-probe" style="background:Highlight;color:HighlightText;position:absolute;left:-9999px">probe</span>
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
    if (parsed.pathname === '/sprite.svg') { res.setHeader('Content-Type', 'image/svg+xml'); res.end(spriteSvg); return; }
    if (parsed.pathname.startsWith('/fonts/') || parsed.pathname.endsWith('.woff2')) { res.statusCode = 204; res.end(); return; }
    if (parsed.pathname === '/Notifications' && parsed.searchParams.get('handler') === 'ShellDialog') {
        res.setHeader('Content-Type', 'text/html'); res.end(commandDialogHtml); return;
    }
    if (parsed.pathname === '/FillOptions') {
        const q = parsed.searchParams.get('q') || '';
        res.setHeader('Content-Type', 'text/html');
        if (q === 'LEGACYHOLD') {
            heldReplies.set('LEGACYHOLD', () => { if (!res.writableEnded) { res.end(fillOptionsHtml(q)); } });
            notifyArrival('LEGACYHOLD');
            return;
        }
        res.end(fillOptionsHtml(q));
        return;
    }
    if (parsed.pathname === '/Search' && parsed.searchParams.get('handler') === 'QuickOptions') {
        const q = parsed.searchParams.get('q') || '';
        quickRequests.push(q);
        res.setHeader('Content-Type', 'text/html');
        if (q === 'HOLD1' || q === 'HOLD2' || q === 'STALEFRESH' || q === 'RAPID') {
            heldReplies.set(q, () => { if (!res.writableEnded) { res.end(quickOptionsHtml(q)); } });
            notifyArrival(q);
            return;
        }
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
const results = [];
let failures = 0;
const errors = [];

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
        heldReplies.clear();
        arrivalWaiters.clear();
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
    const scenario = async (name, fn) => {
        try {
            const detail = await fn();
            results.push({ name, passed: true, detail: detail || null });
        } catch (err) {
            failures++;
            results.push({ name, passed: false, error: err && err.message ? err.message : String(err) });
        }
    };

    await send('Emulation.setDeviceMetricsOverride', { width: 1580, height: 1000, deviceScaleFactor: 1, mobile: false });

    await scenario('Unhighlighted Enter before suggestions arrive submits /Search', async () => {
        await loadFixture();
        await setInputValue('#global-search', 'QDOS31');
        await pressKey('Enter');
        await waitFor(`location.pathname === '/Search' && location.search === '?query=QDOS31'`);
    });

    await scenario('Unhighlighted Enter after suggestions arrive submits /Search', async () => {
        await loadFixture();
        await setInputValue('#global-search', 'QDOS31');
        await waitFor(`!document.querySelector('#global-search-options').hidden`);
        await pressKey('Enter');
        await waitFor(`location.pathname === '/Search' && location.search === '?query=QDOS31'`);
    });

    await scenario('Single matching Case with unhighlighted Enter submits /Search', async () => {
        await loadFixture();
        await setInputValue('#global-search', 'SINGLE');
        await waitFor(`document.querySelectorAll('#global-search-results [role="option"]').length === 2`);
        await pressKey('Enter');
        await waitFor(`location.pathname === '/Search' && location.search === '?query=SINGLE'`);
    });

    await scenario('Highlighted Enter follows the selected record link', async () => {
        await loadFixture();
        await setInputValue('#global-search', 'QDOS31');
        await waitFor(`!document.querySelector('#global-search-options').hidden`);
        await pressKey('ArrowDown');
        assert.equal(await evaluate(`document.querySelector('#global-search').getAttribute('aria-activedescendant')`), 'global-search-option-0');
        await pressKey('Enter');
        await waitFor(`location.pathname === '/Cases/QDOS31-1'`);
    });

    await scenario('Initial ArrowUp on top search selects the footer option', async () => {
        await loadFixture();
        await setInputValue('#global-search', 'QDOS31');
        await waitFor(`!document.querySelector('#global-search-options').hidden`);
        await pressKey('ArrowUp');
        assert.equal(await evaluate(`document.querySelector('#global-search').getAttribute('aria-activedescendant')`), 'global-search-option-all');
    });

    await scenario('Stale list stays visible without blink while Enter submits the typed text', async () => {
        await loadFixture();
        await setInputValue('#global-search', 'AB');
        await waitFor(`!document.querySelector('#global-search-options').hidden`);
        await pressKey('ArrowDown');
        assert.equal(await evaluate(`document.querySelector('#global-search').getAttribute('aria-activedescendant')`), 'global-search-option-0');
        await setInputValue('#global-search', 'XY');
        // Old rows stay visible (no blink), but highlight & aria-activedescendant are cleared.
        assert.equal(await evaluate(`document.querySelector('#global-search-options').hidden`), false, 'Old rows stay visible while stale');
        assert.equal(await evaluate(`document.querySelector('#global-search').getAttribute('aria-activedescendant')`), null, 'Highlight cleared on edit');
        assert.equal(await evaluate(`document.querySelector('#global-search-option-0').getAttribute('aria-selected')`), 'false');
        await pressKey('Enter');
        await waitFor(`location.pathname === '/Search' && location.search === '?query=XY'`, 'Stale Enter submits XY');
    });

    await scenario('ArrowDown while stale awaits fresh fetch and selects in the fresh list', async () => {
        await loadFixture();
        await setInputValue('#global-search', 'AB');
        await waitFor(`!document.querySelector('#global-search-options').hidden`);
        await setInputValue('#global-search', 'STALEFRESH');
        const arrived = waitForArrival('STALEFRESH');
        await pressKey('ArrowDown');
        await arrived;
        // Must NOT highlight the old AB row while waiting for STALEFRESH.
        assert.equal(await evaluate(`document.querySelector('#global-search').getAttribute('aria-activedescendant')`), null, 'Old row not selected while stale');
        assert.equal(await evaluate(`document.querySelector('#global-search-option-0').getAttribute('href')`), '/Cases/AB-1');
        releaseHeld('STALEFRESH');
        await waitFor(`document.querySelector('#global-search-option-0').getAttribute('href') === '/Cases/STALEFRESH-1'`);
        assert.equal(await evaluate(`document.querySelector('#global-search').getAttribute('aria-activedescendant')`), 'global-search-option-0', 'Fresh option 0 selected on arrival');
    });

    await scenario('Earlier valid reply arriving after newer valid text is dropped', async () => {
        await loadFixture();
        const hold1Arrived = waitForArrival('HOLD1');
        await setInputValue('#global-search', 'HOLD1');
        await hold1Arrived;
        // Replace with another valid term HOLD2, then release HOLD1 during HOLD2's pause.
        await setInputValue('#global-search', 'HOLD2');
        releaseHeld('HOLD1');
        await delay(80);
        assert.equal(await evaluate(`document.querySelector('#global-search-options').hidden`), true, 'HOLD1 reply must not install for HOLD2');
        const hold2Arrived = waitForArrival('HOLD2');
        await hold2Arrived;
        releaseHeld('HOLD2');
        await waitFor(`!document.querySelector('#global-search-options').hidden && document.querySelector('#global-search-option-0').getAttribute('href') === '/Cases/HOLD2-1'`);
    });

    await scenario('Rapid ArrowDown inside debounce sends one request (including without AbortController)', async () => {
        await loadFixture();
        await evaluate(`window.AbortController = undefined;`);
        quickRequests.length = 0;
        const rapidArrived = waitForArrival('RAPID');
        await setInputValue('#global-search', 'RAPID');
        await delay(50);
        await pressKey('ArrowDown');
        await rapidArrived;
        await pressKey('ArrowDown');
        await delay(230); // past original 200 ms debounce timer
        assert.equal(quickRequests.filter(q => q === 'RAPID').length, 1, 'Only one RAPID fetch sent');
        releaseHeld('RAPID');
        await waitFor(`!document.querySelector('#global-search-options').hidden`);
    });

    await scenario('Client max-length 300 blocks 301-character suggestion request', async () => {
        await loadFixture();
        quickRequests.length = 0;
        await setInputValue('#global-search', 'A'.repeat(301));
        await delay(260);
        assert.equal(quickRequests.length, 0);
    });

    await scenario('Tab skips tabindex="-1" links, closes popover, and combobox controls named listbox', async () => {
        await loadFixture();
        await setInputValue('#global-search', 'QDOS31');
        await waitFor(`!document.querySelector('#global-search-options').hidden`);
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
        await waitFor(`document.activeElement && document.activeElement.id === 'new-case-btn'`);
        assert.equal(await evaluate(`document.querySelector('#global-search-options').hidden`), true);
    });

    await scenario('Escape closes open popover while preserving text and focus', async () => {
        await loadFixture();
        await setInputValue('#global-search', 'QDOS31');
        await waitFor(`!document.querySelector('#global-search-options').hidden`);
        await pressKey('Escape');
        assert.equal(await evaluate(`document.querySelector('#global-search-options').hidden`), true);
        assert.equal(await evaluate(`document.querySelector('#global-search').value`), 'QDOS31');
        assert.equal(await evaluate(`document.activeElement.id`), 'global-search');
    });

    await scenario('Outside click closes popover', async () => {
        await loadFixture();
        await setInputValue('#global-search', 'QDOS31');
        await waitFor(`!document.querySelector('#global-search-options').hidden`);
        await evaluate(`document.querySelector('#outside-btn').click()`);
        assert.equal(await evaluate(`document.querySelector('#global-search-options').hidden`), true);
    });

    await scenario('Ctrl K opens command palette and Escape restores focus to #global-search', async () => {
        await loadFixture();
        await evaluate(`document.querySelector('#global-search').focus()`);
        await pressKey('k', 2);
        await waitFor(`!document.querySelector('[data-dialog="command-dialog"]').hidden`);
        await pressKey('Escape');
        await waitFor(`document.querySelector('[data-dialog="command-dialog"]').hidden`);
        assert.equal(await evaluate(`document.activeElement.id`), 'global-search');
    });

    await scenario('Existing non-submit picker keeps list visible while typing and keeps original ArrowUp', async () => {
        await loadFixture();
        await setInputValue('#legacy-input', 'QD');
        await waitFor(`!document.querySelector('#legacy-form [data-case-picker-options]').hidden`);
        // Initial ArrowUp from -1 keeps original case-picker.js select(-2) -> penultimate option (index 1 of 3).
        await pressKey('ArrowUp');
        assert.equal(await evaluate(`document.querySelector('#legacy-input').getAttribute('aria-activedescendant')`), 'fill-opt-1', 'Existing picker keeps original ArrowUp behaviour');
        // Editing to a new term keeps the list visible until replaced (pure move, no blink).
        const held = waitForArrival('LEGACYHOLD');
        await setInputValue('#legacy-input', 'LEGACYHOLD');
        assert.equal(await evaluate(`document.querySelector('#legacy-form [data-case-picker-options]').hidden`), false, 'Existing picker keeps list visible on input');
        await held;
        assert.equal(await evaluate(`document.querySelector('#legacy-form [data-case-picker-options]').hidden`), false, 'Existing picker still visible while fetching');
        releaseHeld('LEGACYHOLD');
        await waitFor(`document.querySelector('#fill-opt-0').getAttribute('value') === 'LEGACYHOLD-1'`);
        // Unhighlighted Enter never submits #legacy-form; highlighted Enter fills input.
        await pressKey('Enter');
        await delay(50);
        assert.notEqual(await evaluate(`location.pathname`), '/LegacySubmit');
        await pressKey('ArrowDown');
        await pressKey('Enter');
        assert.equal(await evaluate(`document.querySelector('#legacy-input').value`), 'LEGACYHOLD-1');
        assert.notEqual(await evaluate(`location.pathname`), '/LegacySubmit');
    });

    await scenario('1580px and 760px geometry with SVG footer and long unbroken term', async () => {
        await loadFixture();
        const longTerm = 'CLAIMREFERENCE'.repeat(6);
        await setInputValue('#global-search', longTerm);
        await waitFor(`!document.querySelector('#global-search-options').hidden`);
        await pressKey('ArrowDown');
        const desktop = await evaluate(`(function () {
            var bar = document.querySelector('.utility-bar').getBoundingClientRect();
            var list = document.querySelector('#global-search-results');
            var opt = document.querySelector('#global-search-option-0');
            var svg = document.querySelector('#global-search-option-all > svg.icon');
            return {
                barHeight: Math.round(bar.height),
                overflowX: list.scrollWidth > list.clientWidth + 1,
                outlineStyle: getComputedStyle(opt).outlineStyle,
                hasFooterSvg: Boolean(svg)
            };
        })()`);
        assert.equal(desktop.barHeight, 48);
        assert.equal(desktop.overflowX, false);
        assert.notEqual(desktop.outlineStyle, 'none');
        assert.equal(desktop.hasFooterSvg, true);

        await send('Emulation.setDeviceMetricsOverride', { width: 760, height: 900, deviceScaleFactor: 1, mobile: false });
        await delay(50);
        const narrowOverflow = await evaluate(`(function () {
            var list = document.querySelector('#global-search-results');
            return list.scrollWidth > list.clientWidth + 1;
        })()`);
        assert.equal(narrowOverflow, false);
        await send('Emulation.setDeviceMetricsOverride', { width: 1580, height: 1000, deviceScaleFactor: 1, mobile: false });
        return desktop;
    });

    await scenario('Forced colours applies paired Highlight / HighlightText colours and outline to selected option', async () => {
        await loadFixture();
        await setInputValue('#global-search', 'QDOS31');
        await waitFor(`!document.querySelector('#global-search-options').hidden`);
        await pressKey('ArrowDown');
        await send('Emulation.setEmulatedMedia', { features: [{ name: 'forced-colors', value: 'active' }] });
        await delay(30);
        const colours = await evaluate(`(function () {
            var opt = getComputedStyle(document.querySelector('#global-search-option-0'));
            var probe = getComputedStyle(document.querySelector('#forced-probe'));
            return {
                optBg: opt.backgroundColor,
                optFg: opt.color,
                optOutline: opt.outlineStyle,
                probeBg: probe.backgroundColor,
                probeFg: probe.color
            };
        })()`);
        await send('Emulation.setEmulatedMedia', { features: [] });
        assert.equal(colours.optBg, colours.probeBg, 'Forced-colours background must equal Highlight');
        assert.equal(colours.optFg, colours.probeFg, 'Forced-colours foreground must equal HighlightText');
        assert.notEqual(colours.optOutline, 'none', 'Forced-colours selection must retain outline');
        return colours;
    });

    await scenario('No uncaught browser runtime exceptions', async () => {
        assert.deepEqual(errors, []);
    });
} finally {
    await writeFile(
        join(output, 'evidence.json'),
        JSON.stringify({ total: results.length, passed: results.length - failures, failures, results, errors }, null, 2));
    try { ws?.close(); } catch { /* ignore */ }
    const exited = new Promise(resolve => proc.once('exit', resolve));
    try { proc.kill('SIGKILL'); } catch { /* ignore */ }
    await Promise.race([exited, delay(1000)]);
    server.close();
    try { await rm(profile, { recursive: true, force: true, maxRetries: 5, retryDelay: 50 }); } catch { /* ignore */ }
}

console.log(
    failures ? `${failures} of ${results.length} scenario(s) failed.` : `Every scenario passed (${results.length}/${results.length}).`,
    'Evidence:', join(output, 'evidence.json'));
if (failures) {
    results.filter(r => !r.passed).forEach(r => console.error('FAIL:', r.name, '->', r.error));
}
process.exit(failures ? 1 : 0);
