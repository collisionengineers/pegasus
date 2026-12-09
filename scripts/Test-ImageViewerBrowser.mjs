// Geometry regression for the real Case and Evidence viewer scripts and styles.
// Run on demand: node scripts/Test-ImageViewerBrowser.mjs [browser executable].
// Synthetic canvas photographs name each corner; no live service is used.
import { spawn } from 'node:child_process';
import { createServer } from 'node:http';
import { readFile, mkdir } from 'node:fs/promises';
import { existsSync } from 'node:fs';
import { resolve, join } from 'node:path';
import assert from 'node:assert/strict';

const root = resolve(import.meta.dirname, '..');
const browser = process.argv[2] || process.env.CHROME || [
    '/usr/bin/google-chrome', '/usr/bin/chromium', '/usr/bin/chromium-browser'
].find(existsSync);
if (!browser) { throw new Error('Supply a Chrome, Chromium or Edge executable.'); }
const profile = join(root, 'artifacts', 'image-viewer', new Date().toISOString().replaceAll(/[:.]/g, '-'));
await mkdir(profile, { recursive: true });
const assets = {};
for (const [url, path] of Object.entries({
    '/site.css': 'src/Pegasus.Web/wwwroot/css/site.css',
    '/case.css': 'src/Pegasus.Web/wwwroot/css/case-workspace.css',
    '/precase.css': 'src/Pegasus.Web/wwwroot/css/pre-case-images.css',
    '/site.js': 'src/Pegasus.Web/wwwroot/js/site.js',
    '/case.js': 'src/Pegasus.Web/wwwroot/js/case-workspace.js'
})) { assets[url] = await readFile(join(root, path)); }

const caseViewer = `<div class="case-viewer" data-case-viewer tabindex="-1" hidden>
 <div class="case-viewer-top"><span data-viewer-name></span><span data-viewer-tag></span><span data-viewer-position></span>
 <div data-viewer-view-tools><button data-viewer-rotate>Rotate</button><button data-viewer-zoom><span data-viewer-zoom-label>Zoom</span></button>
 <button data-viewer-crop>Crop</button><a data-viewer-download><span data-viewer-download-label>Download</span></a>
 <label data-viewer-in-report-wrap><input type="checkbox" data-viewer-in-report>In report</label></div>
 <div data-viewer-crop-tools hidden><span data-viewer-crop-status></span><select data-viewer-aspect><option value="free">Free</option></select>
 <button data-viewer-crop-rotate="90">Turn</button><button data-viewer-crop-full>Full</button><button data-viewer-crop-reset>Reset</button>
 <button data-viewer-crop-save>Save</button><button data-viewer-crop-cancel>Cancel</button></div><button data-viewer-close>Close</button></div>
 <button data-viewer-prev>Previous</button><div class="case-viewer-stage" data-viewer-stage><img data-viewer-image hidden><iframe data-viewer-document hidden></iframe><video data-viewer-video hidden></video></div>
 <button data-viewer-next>Next</button><div class="case-viewer-strip" data-viewer-strip></div></div>`;
const evidenceViewer = `<div class="dialog-backdrop evidence-viewer" data-evidence-viewer hidden><section class="dialog dialog--wide">
 <div class="dialog-head"><h2 data-evidence-name></h2><span data-evidence-position></span><a data-evidence-download>Download</a>
 <button data-rotate>Rotate</button><button data-evidence-close>Close</button></div>
 <div class="dialog-body"><div class="viewer-stage" data-evidence-stage data-rotate-target><img data-evidence-image hidden><iframe data-evidence-document hidden></iframe><video data-evidence-video hidden></video></div></div>
 <div class="evidence-precase" data-precase-tools hidden><span class="evidence-precase-set" data-precase-view><button data-precase-crop-start>Crop</button><span data-precase-crop-state></span></span>
 <span class="evidence-precase-set" data-precase-cropping hidden><span class="muted">Drag across the image to frame it</span><button data-precase-crop-apply>Apply</button><button data-precase-crop-clear>Clear</button><button data-precase-crop-cancel>Cancel</button></span>
 <span class="evidence-precase-set"><select data-precase-tag-select><option value="">Add tag</option></select><span data-precase-tag-list></span></span></div>
 <form data-precase-crop-form hidden><input name="intakeAssetId"><input name="expectedVersion"><input name="rotation"><input name="clear"><input name="cropLeft"><input name="cropTop"><input name="cropWidth"><input name="cropHeight"></form>
 <div class="dialog-foot"><button data-evidence-previous>Previous</button><button data-evidence-next>Next</button></div></section></div>`;
function page(kind, standalone) {
    const card = (id, src, crop) => `<div data-preparation-card data-preparation-occurrence="${id}" data-preparation-version="1" data-preparation-in-report="true"
      data-preparation-rotation="0" ${crop ? 'data-preparation-crop-left="0.1" data-preparation-crop-top="0.2" data-preparation-crop-width="0.5" data-preparation-crop-height="0.4"' : 'data-preparation-crop-left="0" data-preparation-crop-top="0" data-preparation-crop-width="1" data-preparation-crop-height="1"'}>
      <a id="${id}" href="${src}" data-evidence-item data-evidence-preparation-occurrence="${id}" data-media-type="image/png" data-file-name="${id}">View</a></div>`;
    const standaloneItems = `<div data-evidence-set><a id="portrait" href="/portrait.svg" data-evidence-item data-evidence-start="true" data-media-type="image/png" data-file-name="portrait">View</a><a id="landscape" href="/landscape.svg" data-evidence-item data-media-type="image/png" data-file-name="landscape">View</a></div><div data-case-viewer-host>${caseViewer.replace('data-case-viewer tabindex', 'data-case-viewer data-viewer-standalone="true" tabindex')}</div>`;
    const contents = standalone ? standaloneItems : kind === 'case'
        ? `<article data-case-record data-case-editing="true"><div data-sticky-block><nav data-section-nav></nav></div><main id="case-main"><section class="record-section" id="section-files" data-section="files"><form id="case-edit-form"></form><div data-evidence-set>${card('portrait', '/portrait.svg', false)}${card('landscape', '/landscape.svg', false)}${card('cropped', '/portrait.svg', true)}</div></section></main></article><div data-case-viewer-host>${caseViewer}</div>`
        : `<div data-evidence-set><a id="portrait" href="/portrait.svg" data-evidence-item data-media-type="image/png" data-file-name="portrait" data-precase-asset="asset" data-precase-rotation="0" data-precase-crop="0.1,0.2,0.5,0.4">View</a><a id="landscape" href="/landscape.svg" data-evidence-item data-media-type="image/png" data-file-name="landscape">View</a><a id="pdf" href="data:application/pdf;base64,JVBERi0xLjQ=" data-evidence-item data-media-type="application/pdf">PDF</a><a id="video" href="data:video/mp4;base64,AAAA" data-evidence-item data-media-type="video/mp4">Video</a></div>${evidenceViewer}`;
    const labelledImages = `<script>
    function labelled(width, height) {
        var canvas = document.createElement('canvas'); canvas.width = width; canvas.height = height;
        var context = canvas.getContext('2d'); context.fillStyle = '#ddd'; context.fillRect(0, 0, width, height);
        [['red', 0, 0, 'TOP LEFT'], ['blue', width - 100, 0, 'TOP RIGHT'],
         ['green', 0, height - 100, 'BOTTOM LEFT'], ['orange', width - 100, height - 100, 'BOTTOM RIGHT']]
            .forEach(function (corner) { context.fillStyle = corner[0]; context.fillRect(corner[1], corner[2], 100, 100);
                context.fillStyle = '#000'; context.font = '18px sans-serif'; context.fillText(corner[3], corner[1], Math.max(120, corner[2] - 10)); });
        return canvas.toDataURL('image/png');
    }
    var images = { '/portrait.svg': labelled(500, 1200), '/landscape.svg': labelled(1400, 500) };
    document.querySelectorAll('[data-evidence-item]').forEach(function (item) { var image = images[item.getAttribute('href')]; if (image) { item.href = image; } });
    </script>`;
    return `<!doctype html><html><head><link rel="stylesheet" href="/site.css"><link rel="stylesheet" href="/case.css"><link rel="stylesheet" href="/precase.css"><style>*{transition:none!important;scroll-behavior:auto!important}</style></head><body>${contents}${labelledImages}<script src="/site.js"></script><script src="/case.js"></script><script>window.fixtureReady=true</script></body></html>`;
}
const server = createServer((req, res) => {
    const path = new URL(req.url, 'http://localhost').pathname;
    if (assets[path]) { res.setHeader('Content-Type', path.endsWith('.css') ? 'text/css' : 'text/javascript'); res.end(assets[path]); return; }
    res.setHeader('Content-Type', 'text/html'); res.end(page(path === '/case' ? 'case' : 'evidence', new URL(req.url, 'http://localhost').searchParams.has('standalone')));
});
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
const origin = `http://127.0.0.1:${server.address().port}`;
const proc = spawn(browser, ['--headless=new', '--disable-gpu', '--no-first-run', '--no-sandbox', `--user-data-dir=${profile}`, '--remote-debugging-port=0', 'about:blank'], { stdio: 'ignore' });
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
let ws;
try {
    let port;
    for (let i = 0; i < 300 && !port; i++) {
        await delay(100);
        try { port = Number((await readFile(join(profile, 'DevToolsActivePort'), 'utf8')).split('\n')[0]); } catch { /* Browser starting. */ }
    }
    assert.ok(port, 'Browser started');
    const target = (await (await fetch(`http://127.0.0.1:${port}/json`)).json()).find(item => item.type === 'page');
    ws = new WebSocket(target.webSocketDebuggerUrl);
    await new Promise(resolve => ws.onopen = resolve);
    let sequence = 0; const pending = new Map(); const errors = [];
    ws.onmessage = event => {
        const message = JSON.parse(event.data);
        if (message.id) { pending.get(message.id)?.(message); pending.delete(message.id); }
        if (message.method === 'Runtime.exceptionThrown') { errors.push(message.params.exceptionDetails); }
    };
    const send = (method, params = {}) => new Promise(resolve => { const id = ++sequence; pending.set(id, resolve); ws.send(JSON.stringify({ id, method, params })); });
    await send('Page.enable'); await send('Runtime.enable');
    const evaluate = async expression => {
        const result = await send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true, userGesture: true });
        assert.ok(!result.result?.exceptionDetails, JSON.stringify(result.result?.exceptionDetails));
        return result.result?.result?.value;
    };
    const wait = async expression => {
        for (let i = 0; i < 200; i++) { if (await evaluate(expression)) { return; } await delay(25); }
        assert.fail('Browser condition did not become true: ' + expression);
    };
    const click = selector => evaluate(`document.querySelector(${JSON.stringify(selector)}).click()`);
    const paint = () => evaluate('new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))');
    let navigation = 0;
    const navigate = async path => {
        const marker = 'fixture=' + ++navigation;
        await send('Page.navigate', { url: origin + path + (path.includes('?') ? '&' : '?') + marker });
        await wait(`location.search.indexOf('${marker}') >= 0 && window.fixtureReady === true`);
    };
    const dimensions = async (width, height) => { await send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1, mobile: false }); await paint(); };
    const boxes = async (stage, image) => evaluate(`(function () {
        var box = document.querySelector(${JSON.stringify(stage)}); var stage = box.getBoundingClientRect();
        var img = document.querySelector(${JSON.stringify(image)}); var rect = img.getBoundingClientRect();
        return { stage: { left: stage.left + box.clientLeft, top: stage.top + box.clientTop,
                right: stage.left + box.clientLeft + box.clientWidth, bottom: stage.top + box.clientTop + box.clientHeight },
            image: { left: rect.left, top: rect.top, right: rect.right, bottom: rect.bottom }, clip: img.style.clipPath };
    })()`);
    const clippedCase = () => evaluate(`(function () {
        var img = document.querySelector('[data-viewer-image]');
        var box = document.querySelector('[data-viewer-stage]'), stage = box.getBoundingClientRect();
        var rect = img.getBoundingClientRect(), matrix = new DOMMatrixReadOnly(getComputedStyle(img).transform);
        var inset = (img.style.clipPath.match(/[-0-9.]+(?=%)/g) || []).map(Number);
        if (!inset.length) { inset = [0, 0, 0, 0]; }
        if (inset.length !== 4) { return null; }
        var xs = [inset[3] / 100, 1 - inset[1] / 100], ys = [inset[0] / 100, 1 - inset[2] / 100];
        var points = [];
        xs.forEach(function (x) { ys.forEach(function (y) {
            var dx = (x - .5) * img.clientWidth, dy = (y - .5) * img.clientHeight;
            points.push({ x: rect.left + rect.width / 2 + matrix.a * dx + matrix.c * dy,
                y: rect.top + rect.height / 2 + matrix.b * dx + matrix.d * dy });
        }); });
        return { stage: { left: stage.left + box.clientLeft, top: stage.top + box.clientTop,
                right: stage.left + box.clientLeft + box.clientWidth, bottom: stage.top + box.clientTop + box.clientHeight },
            scroll: { left: box.scrollLeft, top: box.scrollTop, maxLeft: box.scrollWidth - box.clientWidth, maxTop: box.scrollHeight - box.clientHeight },
            painted: { left: Math.min(...points.map(p => p.x)), top: Math.min(...points.map(p => p.y)),
                right: Math.max(...points.map(p => p.x)), bottom: Math.max(...points.map(p => p.y)) }, inset: inset };
    })()`);
    const inside = (outer, inner, label) => {
        assert.ok(inner.left >= outer.left - 1 && inner.top >= outer.top - 1 && inner.right <= outer.right + 1 && inner.bottom <= outer.bottom + 1,
            `${label}: ${JSON.stringify({ outer, inner })}`);
    };
    const twiceFit = (zoom, fit, label) => {
        for (const [start, end] of [['left', 'right'], ['top', 'bottom']]) {
            const fittedSize = fit.painted[end] - fit.painted[start];
            const zoomedSize = zoom.painted[end] - zoom.painted[start];
            assert.ok(Math.abs(zoomedSize - 2 * fittedSize) <= 2,
                `${label}: zoom ${zoomedSize}, Fit ${fittedSize}`);
        }
    };
    const zoomCorners = async label => {
        for (const [x, y, corner] of [['min', 'min', 'top left'], ['max', 'min', 'top right'],
            ['min', 'max', 'bottom left'], ['max', 'max', 'bottom right']]) {
            await evaluate(`(function () { var s = document.querySelector('[data-viewer-stage]');
                s.scrollLeft = '${x}' === 'max' ? s.scrollWidth : 0;
                s.scrollTop = '${y}' === 'max' ? s.scrollHeight : 0; })()`);
            await paint();
            const measured = await clippedCase();
            const point = { x: x === 'max' ? measured.painted.right : measured.painted.left,
                y: y === 'max' ? measured.painted.bottom : measured.painted.top };
            assert.ok(point.x >= measured.stage.left - 2 && point.x <= measured.stage.right + 2
                && point.y >= measured.stage.top - 2 && point.y <= measured.stage.bottom + 2,
                `${label} ${corner}: ${JSON.stringify({ point, measured })}`);
            assert.ok(Math.abs(measured.scroll.left - (x === 'max' ? measured.scroll.maxLeft : 0)) <= 1
                && Math.abs(measured.scroll.top - (y === 'max' ? measured.scroll.maxTop : 0)) <= 1,
                'The browser reached the requested scroll extreme');
        }
    };
    for (const [width, height] of [[1440, 900], [1280, 720], [760, 520]]) {
        await dimensions(width, height);
        for (const id of ['portrait', 'landscape']) {
            await navigate('/case'); await click('#' + id);
            await wait("document.querySelector('[data-viewer-image]').naturalWidth > 0 && !document.querySelector('[data-case-viewer]').hidden");
            const fits = [], resizedFits = [];
            for (let turn = 0; turn < 4; turn++) {
                await paint();
                const fitted = await clippedCase();
                inside(fitted.stage, fitted.painted, `Case ${id}, ${width}x${height}, Fit turn ${turn}`);
                fits.push(fitted);
                await dimensions(900, 600);
                resizedFits.push(await clippedCase());
                await dimensions(width, height);
                await click('[data-viewer-rotate]');
            }
            await paint();
            const initialFit = await boxes('[data-viewer-stage]', '[data-viewer-image]');
            inside(initialFit.stage, initialFit.image, `Case ${id} initial Fit`);
            await click('[data-viewer-zoom]'); await paint();
            const magnified = await clippedCase();
            assert.ok(magnified.painted.right - magnified.painted.left > initialFit.image.right - initialFit.image.left,
                'Zoom magnifies the displayed photograph');
            for (let turn = 0; turn < 4; turn++) {
                await paint();
                twiceFit(await clippedCase(), fits[turn], `Case ${id}, turn ${turn}`);
                await zoomCorners(`Case ${id}, ${width}x${height}, turn ${turn}`);
                await dimensions(900, 600);
                twiceFit(await clippedCase(), resizedFits[turn], `Case ${id}, resized while zoomed`);
                await zoomCorners(`Case ${id}, resized while zoomed`);
                await dimensions(width, height);
                await click('[data-viewer-rotate]');
            }
            await paint();
            if (id === 'portrait') {
                const clicked = await evaluate(`(function () {
                    var stage = document.querySelector('[data-viewer-stage]');
                    var frame = stage.querySelector('.case-viewer-zoom-frame'), r = stage.getBoundingClientRect();
                    for (var y = r.top + 10; y < r.bottom - 10; y += 20) {
                        for (var x = r.left + 10; x < r.right - 10; x += 20) {
                            if (document.elementFromPoint(x, y) === frame) { frame.click(); return true; }
                        }
                    }
                    return false;
                })()`);
                assert.ok(clicked, 'The zoom frame exposes a letterbox area to click');
            } else { await click('[data-viewer-zoom]'); }
            await paint();
            assert.equal(await evaluate("document.querySelector('[data-viewer-stage]').classList.contains('is-zoomed')"), false,
                'Clicking the zoomed letterbox returns to Fit');
            const fitAgain = await boxes('[data-viewer-stage]', '[data-viewer-image]');
            inside(fitAgain.stage, fitAgain.image, 'Fit again after Zoom');
        }
        await navigate('/case?standalone=1');
        await wait("document.querySelector('[data-viewer-image]').naturalWidth > 0 && !document.querySelector('[data-case-viewer]').hidden");
        for (let turn = 0; turn < 4; turn++) {
            await click('[data-viewer-zoom]'); await paint();
            await zoomCorners(`Standalone, ${width}x${height}, turn ${turn}`);
            await click('[data-viewer-zoom]'); await paint();
            await click('[data-viewer-rotate]');
        }
        await click('[data-viewer-next]'); await paint();
        assert.equal(await evaluate("document.querySelector('[data-viewer-name]').textContent"), 'landscape');
        const nextFit = await boxes('[data-viewer-stage]', '[data-viewer-image]');
        inside(nextFit.stage, nextFit.image, 'Standalone next image in Fit');
        await navigate('/case'); await click('#cropped');
        await wait("document.querySelector('[data-viewer-image]').naturalWidth > 0 && document.querySelector('[data-viewer-image]').style.clipPath !== ''");
        await paint();
        const originalClip = (await clippedCase()).inset;
        const cropFits = [], resizedCropFits = [];
        for (let turn = 0; turn < 4; turn++) {
            await paint();
            const fittedCrop = await clippedCase();
            fittedCrop.inset.forEach((value, i) => assert.ok(Math.abs(value - originalClip[i]) < .0001, 'Fit keeps the same crop pixels'));
            inside(fittedCrop.stage, fittedCrop.painted, `Case crop, ${width}x${height}, Fit turn ${turn}`);
            cropFits.push(fittedCrop);
            await dimensions(900, 600);
            resizedCropFits.push(await clippedCase());
            await dimensions(width, height);
            await click('[data-viewer-rotate]');
        }
        await paint();
        await click('[data-viewer-zoom]'); await paint();
        for (let turn = 0; turn < 4; turn++) {
            const measured = await clippedCase();
            measured.inset.forEach((value, i) => assert.ok(Math.abs(value - originalClip[i]) < .0001, 'Zoom keeps the same crop pixels'));
            twiceFit(measured, cropFits[turn], `Case crop, turn ${turn}`);
            await zoomCorners(`Case crop, ${width}x${height}, turn ${turn}`);
            await dimensions(900, 600);
            twiceFit(await clippedCase(), resizedCropFits[turn], 'Case crop resized while zoomed');
            await zoomCorners('Case crop resized while zoomed');
            await dimensions(width, height);
            await click('[data-viewer-rotate]'); await paint();
        }
        await click('[data-viewer-zoom]'); await paint();
        const restoredCrop = await clippedCase();
        inside(restoredCrop.stage, restoredCrop.painted, 'Cropped Fit after Zoom');
        await dimensions(900, 600);
        const resized = await clippedCase();
        inside(resized.stage, resized.painted, 'Case crop after resize');
        await dimensions(width, height);
        await click('[data-viewer-crop]'); await paint();
        assert.equal(await evaluate("document.querySelector('[data-viewer-image]').style.clipPath"), '', 'Crop editor shows the whole source');
        inside((await boxes('[data-viewer-stage]', '[data-viewer-image]')).stage, (await boxes('[data-viewer-stage]', '[data-viewer-image]')).image, 'Case crop source');
        for (const id of ['portrait', 'landscape']) {
            await navigate('/evidence'); await click('#' + id);
            await wait("document.querySelector('[data-evidence-image]').naturalWidth > 0 && !document.querySelector('[data-evidence-viewer]').hidden");
            for (let turn = 0; turn < 4; turn++) {
                await paint(); const measured = await boxes('[data-evidence-stage]', '[data-evidence-image]');
                inside(measured.stage, measured.image, `Evidence ${id}, ${width}x${height}, turn ${turn}`);
                await click('[data-rotate]');
            }
            if (id === 'portrait') {
                await paint(); await click('[data-precase-crop-start]'); await paint();
                const layer = await boxes('[data-evidence-stage]', '[data-precase-crop-layer]');
                const photo = await boxes('[data-evidence-stage]', '[data-evidence-image]');
                const controls = await evaluate(`(function () { var head = document.querySelector('.evidence-viewer .dialog-head').getBoundingClientRect();
                    var foot = document.querySelector('.evidence-viewer .dialog-foot').getBoundingClientRect();
                    return { head: { top: head.top, bottom: head.bottom }, foot: { top: foot.top, bottom: foot.bottom }, height: innerHeight }; })()`);
                assert.ok(controls.head.top >= 0 && controls.foot.bottom <= controls.height, 'Evidence controls remain visible');
                assert.ok(controls.head.bottom <= photo.stage.top && controls.foot.top >= photo.stage.bottom, 'Evidence stage stays between its controls');
                for (const edge of ['left', 'top', 'right', 'bottom']) { assert.ok(Math.abs(layer.image[edge] - photo.image[edge]) <= 1, 'Crop layer matches painted photo'); }
                await dimensions(900, 600);
                const resizedLayer = await boxes('[data-evidence-stage]', '[data-precase-crop-layer]');
                const resizedPhoto = await boxes('[data-evidence-stage]', '[data-evidence-image]');
                inside(resizedPhoto.stage, resizedPhoto.image, 'Evidence photo after resize');
                for (const edge of ['left', 'top', 'right', 'bottom']) { assert.ok(Math.abs(resizedLayer.image[edge] - resizedPhoto.image[edge]) <= 1, 'Crop layer follows resize'); }
                await dimensions(width, height);
            }
        }
        await navigate('/evidence'); await click('#pdf');
        assert.equal(await evaluate("document.querySelector('[data-evidence-document]').hidden"), false, 'PDF uses the document frame');
        await click('[data-evidence-close]'); await click('#video');
        assert.equal(await evaluate("document.querySelector('[data-evidence-video]').hidden"), false, 'Video uses the video control');
    }
    // At a narrow width the real crop toolbar wraps, changing the stage while
    // the browser window stays the same size. Both layer states must follow it.
    await dimensions(420, 520);
    await navigate('/evidence'); await click('#portrait');
    await wait("document.querySelector('[data-evidence-image]').naturalWidth > 0 && document.querySelector('[data-precase-crop-view]')");
    await paint();
    const beforeCrop = await boxes('[data-evidence-stage]', '[data-evidence-image]');
    await click('[data-precase-crop-start]'); await paint();
    const cropLayer = await boxes('[data-evidence-stage]', '[data-precase-crop-layer]');
    const cropPhoto = await boxes('[data-evidence-stage]', '[data-evidence-image]');
    assert.notEqual(cropPhoto.stage.bottom - cropPhoto.stage.top, beforeCrop.stage.bottom - beforeCrop.stage.top,
        'The real crop toolbar changes the stage height by wrapping');
    inside(cropPhoto.stage, cropPhoto.image, 'Narrow crop photo remains inside its resized stage');
    for (const edge of ['left', 'top', 'right', 'bottom']) {
        assert.ok(Math.abs(cropLayer.image[edge] - cropPhoto.image[edge]) <= 1, 'Editable frame follows toolbar reflow');
    }
    await click('[data-precase-crop-cancel]'); await paint();
    const viewLayer = await boxes('[data-evidence-stage]', '[data-precase-crop-view]');
    const viewPhoto = await boxes('[data-evidence-stage]', '[data-evidence-image]');
    inside(viewPhoto.stage, viewPhoto.image, 'Cancelled crop photo fits the restored stage');
    for (const edge of ['left', 'top', 'right', 'bottom']) {
        assert.ok(Math.abs(viewLayer.image[edge] - viewPhoto.image[edge]) <= 1, 'Recorded crop follows Cancel reflow');
    }
    assert.deepEqual(errors, [], 'Viewer scripts raised no errors');
    console.log('PASS Case and Evidence viewer geometry');
} finally {
    if (ws) { ws.close(); }
    proc.kill(); server.close();
}
