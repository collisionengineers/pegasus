// Browser evidence for the Case page's own script: section jumps across lazy sections (issues 1496 and
// 1497), report wording the Case refused (issues 1814 and 2043), wording blocks left as drawn (issue
// 2042), what the redraw after a save keeps (issue 2110), the Case alert check before Generate report
// and Send report (v61), and pinned notes' pin, Undo and double-press guard with Record chase in Actions
// (v60), a Mileage source pick made while a save is in flight (PR 2461), Look up DVLA & MOT pressed
// straight from a changed registration (issue 2951), and how Close case posts with and without the
// rejection e-mail tick (issue 3120). Runs the production case-workspace.js against
// a fixture Case page and scripted local answers in an isolated headless Chrome, Chromium or Edge
// profile. On demand, not in CI; it makes no request beyond its own local server.
// Usage: node scripts/Test-CasePageBrowser.mjs [absolute-path-to-browser]
//        or CHROME in the environment.
// Every scenario runs; the exit code is 1 when any failed. Evidence is written under
// artifacts/case-page/browser/.
import { spawn } from 'node:child_process';
import { createServer } from 'node:http';
import { readFile, mkdir, writeFile } from 'node:fs/promises';
import { existsSync } from 'node:fs';
import { resolve, join } from 'node:path';
import assert from 'node:assert/strict';

const root = resolve(import.meta.dirname, '..');
const browser = process.argv[2] || process.env.CHROME || [
    join(process.env.ProgramFiles || '', 'Google/Chrome/Application/chrome.exe'),
    join(process.env['ProgramFiles(x86)'] || '', 'Microsoft/Edge/Application/msedge.exe'),
    '/usr/bin/google-chrome', '/usr/bin/chromium', '/usr/bin/chromium-browser'
].find(existsSync);
if (!browser) { throw new Error('Supply the Chrome, Chromium or Edge executable path.'); }
const output = join(root, 'artifacts/case-page/browser', new Date().toISOString().replaceAll(/[:.]/g, '-'));
await mkdir(output, { recursive: true });
// The shared layout script first, as the layout loads it: the Case page's script reads its helpers.
const siteScript = await readFile(join(root, 'src/Pegasus.Web/wwwroot/js/site.js'));
const workspaceScript = await readFile(join(root, 'src/Pegasus.Web/wwwroot/js/case-workspace.js'));
// The production stylesheets, linked only where a scenario measures layout (?styles=1).
const siteStyles = await readFile(join(root, 'src/Pegasus.Web/wwwroot/css/site.css'));
const workspaceStyles = await readFile(join(root, 'src/Pegasus.Web/wwwroot/css/case-workspace.css'));
// The sentence a wording change is refused with on the page, read from its one owner.
const wordingOwner = await readFile(join(root, 'src/Pegasus.Web/Presentation/ReportWordingEdits.cs'), 'utf8');
const wordingRefusal = /const string Unavailable =\s*"([^"]+)";/.exec(wordingOwner)[1]
    + /const string UnavailableOnPage = Unavailable \+ "([^"]+)";/.exec(wordingOwner)[1];

// The page as the Case page draws it, as far as the frame's script reads it: the sticky block and its
// section row with a phone's section button and the links (standing 19px lower at the top of the page
// than once it has stuck, as under the real page's padding), the sections in their order with the
// deferred ones as placeholders (Vehicle and Valuation while reading; Files and Notes always), the
// ribbon's Actions menu, the aside's blocker
// links and its scrolling Report not ready list and, while editing, the Save form, a guide card with
// Get valuation and its notices, the valuation calculator's two Other rows and its preview, the Repair
// Spec's More menu, tab strip and line grid with its Delete all dialog, the Report section's tabs and wording panel with two blocks, and an image tile in Files with
// its rotate button and tag picker. The page scrolls smoothly, as site.css has it. ?editing=1 edits,
// ?section= addresses a section, ?short=a,b gives those sections a short body, ?close=1 offers Close
// case with its dialog and draws the e-mail dialogue's mount.
function fixture() {
    return `<!doctype html><html><head><meta charset="utf-8"><title>Case page fixture</title>
    <style>
    html{scroll-behavior:smooth}body{margin:0;padding-top:19px;font:13px sans-serif}
    [data-sticky-block]{position:sticky;top:0;height:96px;background:#fff;z-index:1}
    .section-menu{display:none}
    .record-section{box-sizing:border-box;height:1200px;overflow:hidden;border-top:1px solid #999}
    .record-section.is-short{height:300px}.record-section.section-placeholder{height:120px}
    h2{margin:0;height:30px}.cell{height:40px}.cell--top{margin-top:30px}.cell--deep{margin-top:800px}
    [data-case-aside]{position:fixed;right:0;top:120px;width:180px;max-height:300px;overflow-y:auto}[hidden]{display:none}
    .report-not-ready>.panel-body{max-height:100px;overflow-y:auto}.tall{height:400px}
    body.images-long #section-files{height:auto;min-height:1600px;overflow:visible}
    body.images-long [data-image-grid]{display:grid;grid-template-columns:repeat(4,200px)}
    body.images-long [data-image-tile]{height:160px;box-sizing:border-box;border:1px solid #999}
    body.images-long [data-case-viewer]{position:fixed;inset:0;background:white;z-index:5}
    </style></head><body>
    <script>
    var params = new URLSearchParams(location.search);
    var editing = params.get('editing') === '1';
    var leaseFixture = params.get('heartbeat') === '1';
    if (leaseFixture) {
        // Stay on the fixture server. A visible tab asks for a beat immediately.
        window.beacons = [];
        Object.defineProperty(navigator, 'sendBeacon', { configurable: true, value: function (url, body) {
            beacons.push({ url: url, lease: body.get('editLeaseToken'), reference: body.get('reference') });
            return true;
        } });
        document.write('<a id="leave-case" href="/list">Cases</a>');
    }
    function beatNow() { document.dispatchEvent(new Event('visibilitychange')); }
    var addressed = (params.get('section') || '').toLowerCase();
    var shortOnes = (params.get('short') || '').split(',');
    // ?check=1 draws Generate report, both Send report openers and the dialogs they use. The alerts the
    // check's read answers with: one, none (?alerts=0) or one unbroken 500-character value (?alerts=long).
    var reportCheck = params.get('check') === '1';
    window.standing = params.get('alerts') === '0' ? []
        : params.get('alerts') === 'long' ? ['https://example.invalid/' + new Array(477).join('a')] : ['Hold the figures.'];
    if (params.get('styles') === '1') {
        document.write('<link rel="stylesheet" href="/site.css"><link rel="stylesheet" href="/workspace.css">');
    }
    var order = ['overview', 'claim', 'vehicle', 'valuation', 'estimate', 'settlement', 'report', 'files', 'notes'];
    var parentOf = { valuation: 'vehicle' };
    var lazy = editing ? { files: 1, notes: 1 } : { vehicle: 1, valuation: 1, files: 1, notes: 1 };
    window.trace = []; window.holding = {}; window.held = {}; window.failing = {};
    window.state = { version: 1, lease: editing ? 'lease-1' : '', reference: 'CL-1', wording: 'Composed.', heading: 'Nature of Incident',
        // The wording blocks in the order the Case holds them; the Repair Spec's lines, which a changed
        // spec writes afresh with new ids; the image's preparation; the Other rows the calculation records.
        order: ['nature', 'settlement'], lines: [{ id: 'L1', text: 'Bumper' }, { id: 'L2', text: 'Wing' }, { id: 'L3', text: 'Door' }],
        lineSeq: 3, identities: '', estimateName: 'Engineer', labourRate: '45',
        prep: { version: 1, rotation: 0, inReport: params.get('images') === 'report', order: 1 }, others: [],
        // The Cazana card's figures and the calculation the Case records (selection.Opening).
        cazana: { retail: '', trade: '' }, opening: 'calc-1' };
    var manyImages = params.get('images') === 'many';
    if (manyImages) { document.body.classList.add('images-long'); state.prep.inReport = true; }
    // The Case's images by occurrence: occ1 is the one above (state.prep); ?images=report draws two more, so
    // the three stand in the report at places 1, 2 and 3, each at preparation version 1.
    state.images = { occ1: state.prep };
    if (params.get('images') === 'report') {
        state.images.occ2 = { version: 1, rotation: 0, inReport: true, order: 2 };
        state.images.occ3 = { version: 1, rotation: 0, inReport: true, order: 3 };
    }
    if (manyImages) {
        for (var n = 2; n <= 24; n++) {
            state.images['occ' + n] = { version: 1, rotation: 0, inReport: true, order: n };
        }
    }
    // What Get valuation and the calculation's preview answer: Cazana cannot value the vehicle or gives
    // figures; the preview cannot be reached, or Core works the calculation out unless it cannot
    // (calculable false), when it refuses and the Save records no calculation.
    window.getAnswer = 'not_valued'; window.previewFails = false; window.calculable = true;
    // While false the Case's report cannot be put together: a save carrying wording is refused, and the
    // page as the Case then stands draws the wording panel without its blocks. pageDrawsBlocks makes the
    // page draw them all the same, for a page and a Save that disagree.
    window.reportReady = true; window.pageDrawsBlocks = false;
    var wordingRefusal = ${JSON.stringify(wordingRefusal)};
    // The addressed section and its parent draw with the page, as SectionIsDeferred has it.
    function deferred(key) {
        return !!lazy[key] && key !== addressed && key !== parentOf[addressed]
            && !(addressed === 'vehicle' && parentOf[key] === 'vehicle');
    }
    function attributes(key) {
        return ' id="section-' + key + '" data-section="' + key + '"'
            + (parentOf[key] ? ' data-section-parent="' + parentOf[key] + '"' : '');
    }
    function saveForm() {
        return '<form id="case-edit-form" method="post" action="/case?handler=Save"><input name="id" type="hidden" value="case">'
            + '<input name="expectedVersion" type="hidden" value="' + state.version + '" data-carry-forward>'
            + '<input name="editLeaseToken" type="hidden" value="' + state.lease + '" data-carry-forward>'
            + '<input name="operationKey" type="hidden" value="save-' + state.version + '" data-carry-forward>'
            + '<div class="fc"><div class="fv">' + state.reference + '</div>'
            + '<input id="reference" class="fi" name="reference" value="' + state.reference + '"></div></form>';
    }
    // The Vehicle section's mileage while editing, as _CaseVehicle draws it: the box with the opened
    // pair and the typed flag, the unit, and the Mileage source list standing on the looked-up figure.
    function mileage() {
        return '<div class="fc" data-mileage-source data-mileage-opened="49089" data-source-word="Lookup" data-custom-word="Custom" data-absent-word="Not recorded">'
            + '<div class="fv">Lookup</div><select id="edit-mileage-source" class="fi" name="mileageSourceId" form="case-edit-form">'
            + '<option value="" data-typed-choice>Custom</option>'
            + '<option value="c-lookup" selected data-value="49089" data-unit="miles" data-word="Lookup">Lookup</option>'
            + '<option value="c-a" data-value="50921" data-unit="miles" data-word="Extracted">A</option>'
            + '<option value="c-b" data-value="80467" data-unit="kilometres" data-word="Extracted">B</option></select></div>'
            + '<input type="hidden" name="mileageTyped" value="false" form="case-edit-form">'
            + '<input type="hidden" name="mileageOpenedPresent" value="true" form="case-edit-form">'
            + '<input type="hidden" name="mileageOpened" value="49089" form="case-edit-form">'
            + '<input type="hidden" name="mileageUnitOpened" value="miles" form="case-edit-form">'
            + '<input id="edit-mileage" class="fi mono" name="vehicleMileage" type="number" form="case-edit-form" value="49089">'
            + '<select id="edit-mileage-unit" class="fi" name="vehicleMileageUnit" form="case-edit-form" data-typed-with="edit-mileage">'
            + '<option value="miles" selected>Miles</option><option value="kilometres">Kilometres</option></select>';
    }
    // ?registration=1 draws the registration box, the lookup's form above it, the Make a change of
    // registration clears and the registration question, as _CaseVehicle and _CaseVehicleLookup draw them.
    var registering = params.get('registration') === '1';
    state.registration = 'AB12CDE'; state.make = 'FORD';
    function registration() {
        return '<form method="post" action="/case?handler=RequestVehicleLookup" data-reads-registration data-vehicle-lookup>'
            + '<input type="hidden" name="registration" value="' + state.registration + '">'
            + '<button type="submit" id="lookup" class="btn btn--small">Look up DVLA &amp; MOT</button></form>'
            + '<input id="edit-registration" class="fi mono" name="vehicleRegistration" form="case-edit-form" maxlength="20" value="' + state.registration + '">'
            + '<input id="edit-make" class="fi" name="vehicleMake" form="case-edit-form" value="' + state.make + '">';
    }
    function registrationQuestion() {
        return '<div id="case-registration-change-dialog" class="dialog-backdrop" data-dialog="case-registration-change-dialog" hidden>'
            + '<section class="dialog" role="alertdialog" aria-modal="true"><p><span data-registration-old></span> <span data-registration-new></span></p>'
            + '<button type="button" id="keep-registration" data-dialog-close>Cancel</button>'
            + '<button type="submit" form="case-edit-form" name="confirmRegistrationChange" value="true" id="change-registration" data-registration-confirm>Change registration</button></section></div>';
    }
    function body(key) {
        var inside = '';
        if (key === 'overview' && editing) { inside = saveForm(); }
        if (key === 'vehicle' && editing) { inside = (registering ? registration() : '') + mileage(); }
        if (key === 'claim') {
            inside = '<div class="cell cell--top" data-field="claim-number">Claim number</div>'
                + '<div class="cell cell--deep" data-field="incident-date">Incident date</div>';
        }
        if (key === 'valuation') { inside = '<div class="cell cell--top" data-field="retail-trade">Retail/Trade</div>' + (editing ? calculator() : ''); }
        if (key === 'settlement') { inside = '<a id="to-valuation" href="/case?section=valuation" data-section-jump="valuation">Valuation</a>'; }
        if (key === 'estimate' && editing) { inside = estimate(); }
        if (key === 'notes' && pinning) { inside = noteRows(); }
        if (key === 'files' && editing) {
            inside = (manyImages ? '<span data-image-report-count>' + Object.keys(state.images).filter(function (id) { return state.images[id].inReport; }).length + '</span>' : '') + imageTile();
        }
        if (key === 'report' && editing) {
            var blocks = {
                nature: function (slot) { return wordingRow(slot, 'nature', 'Nature of Incident', state.heading, 'Composed.', state.wording); },
                settlement: function (slot) { return wordingRow(slot, 'settlement', 'Repair settlement', 'Repair settlement', 'Composed settlement.', 'Composed settlement.'); }
            };
            inside = '<div data-report><div role="tablist" data-report-tabs hidden>'
                + '<button type="button" role="tab" id="tab-report" data-report-tab="report" aria-selected="true">Report</button>'
                + '<button type="button" role="tab" id="tab-fee" data-report-tab="fee" aria-selected="false">Fee</button></div>'
                + '<div data-report-pane="report"></div><div data-report-pane="fee"></div></div>'
                + '<div class="sub-panel wording" data-report-wording data-wording-refusal="' + wordingRefusal + '"><div data-wording-settings></div>'
                + (reportReady || pageDrawsBlocks
                    ? '<div data-wording-list>' + state.order.map(function (block, slot) { return blocks[block](slot); }).join('') + '</div>'
                    : '')
                + '</div>';
        }
        if (key === 'report' && reportCheck) { inside = reportHead() + inside; }
        return '<section class="record-section panel' + (shortOnes.indexOf(key) >= 0 ? ' is-short' : '') + '"' + attributes(key)
            + (key === 'estimate' ? ' data-estimate-section' : '') + '>'
            + '<h2>' + key + '</h2>' + inside + '</section>'
            + (key === 'estimate' && editing ? deleteLinesDialog() : '');
    }
    // Generate report and the Report head's Send report as _CaseReport marks them.
    function reportHead() {
        return '<form method="post" action="/case?handler=GenerateReport" id="case-generate-report-form" data-generate-report data-alert-check="Generate report">'
            + '<button type="submit" id="generate">Generate report</button></form>'
            + '<button type="button" id="send-head" data-alert-check="Send report" data-dialog-open="case-send-report-dialog">Send report</button>';
    }
    // ?pins=1 pins three notes, newest pin first, the first of them long; ?chase=1 offers Record chase.
    var pinning = params.get('pins') === '1', chasing = params.get('chase') === '1';
    var urgency = params.get('urgency') === '1';
    window.urgent = params.get('urgent') === '1';
    window.urgencyAvailable = true;
    function urgencyForm() {
        return '<form method="post" action="/case?handler=SetCaseUrgency" id="case-urgency-form">'
            + '<input type="hidden" name="isUrgent" value="' + !urgent + '">'
            + '<input type="hidden" name="expectedVersion" value="' + state.version + '">'
            + '<input type="hidden" name="operationKey" value="urgent-' + state.version + '">'
            + '<button type="submit" data-case-urgency><svg class="icon" aria-hidden="true"><use href="#icon-zap"></use></svg>'
            + '<span>' + (urgent ? 'Clear urgent mark' : 'Mark as urgent') + '</span></button></form>';
    }
    var noteTexts = { n1: new Array(30).join('The repairer found more damage to the boot floor. '), n2: 'Keys are with the garage.', n3: 'Ring after 4pm.' };
    window.pinned = ['n1', 'n2', 'n3']; window.pinNotice = '';
    function pinForm(kind, id, isPinned, button) {
        return '<form method="post" action="/case?handler=PinCaseNote" id="' + (kind === 'card' ? 'unpin-aside-' : 'pin-note-') + id + '" class="'
            + (kind === 'card' ? 'pin-form' : 'note-pin-form') + '" data-pin-form="' + kind + '" data-undo-key="undo-' + id + '" data-undo-label="Undo">'
            + '<input type="hidden" name="__RequestVerificationToken" value="token"><input type="hidden" name="noteId" value="' + id + '">'
            + '<input type="hidden" name="pinned" value="' + !isPinned + '"><input type="hidden" name="operationKey" value="press-' + id + '">'
            + '<input type="hidden" name="section" value="notes"><button type="submit" data-busy-label="Working" class="pin-toggle' + (isPinned ? ' is-pinned' : '')
            + '" aria-label="' + (isPinned ? 'Unpin' : 'Pin') + '" ' + button + '="' + id + '"><span class="pin-word" aria-hidden="true">'
            + (isPinned ? 'Unpin' : 'Pin') + '</span><svg class="icon" aria-hidden="true"></svg></button></form>';
    }
    function pinnedCard() {
        if (!pinning || !pinned.length) { return ''; }
        return '<section class="panel context-card pins" id="aside-pinned-notes" data-pinned-notes><div class="panel-head"><h2>Pinned notes</h2></div>'
            + '<div class="panel-body"><div class="pins-scroll" data-pins-scroll><ul class="pin-list">' + pinned.map(function (id) {
                return '<li class="pin" data-pinned-note="' + id + '"><div class="pin-head"><span class="pin-who"><b>A Engineer</b></span>'
                    + pinForm('card', id, true, 'data-unpin-aside-note') + '</div><p class="pin-text" id="pin-text-' + id + '" data-pin-text>' + noteTexts[id] + '</p>'
                    + '<button type="button" class="pin-more" data-pin-more="' + id + '" data-more="Show more" data-less="Show less" hidden>Show more</button></li>';
            }).join('') + '</ul></div></div></section>';
    }
    function noteRows() {
        return '<div class="notes-timeline" data-case-history="notes">' + Object.keys(noteTexts).map(function (id) {
            var isPinned = pinned.indexOf(id) >= 0;
            return '<div class="note' + (isPinned ? ' is-pinned' : '') + '"><span class="nw">10:00</span><div class="nb"><div class="note-row-head"><b>A Engineer</b>'
                + pinForm('row', id, isPinned, 'data-pin-note') + '</div><div class="note-text">' + noteTexts[id].slice(0, 40) + '</div></div></div>';
        }).join('') + '</div>';
    }
    function chaseDialog() {
        if (!chasing) { return ''; }
        return '<div id="case-chase-dialog" class="dialog-backdrop" data-dialog="case-chase-dialog" hidden><section class="dialog" role="dialog" aria-modal="true">'
            + '<form method="post" action="/case?handler=RecordManualChase"><input name="recipient" value="Claims team" data-dialog-initial-focus>'
            + '<button type="submit" id="record">Record chase</button></form></section></div>';
    }
    // Close case as _CaseDialogs draws it: the outcome, the reason and the rejection's e-mail tick,
    // which site.js shows for its outcome and marks the close form by.
    var closing = params.get('close') === '1';
    function closeCaseDialog() {
        return '<div id="case-close-dialog" class="dialog-backdrop" data-dialog="case-close-dialog" hidden>'
            + '<section class="dialog dialog--compact" role="dialog" aria-modal="true" aria-labelledby="case-close-dialog-title">'
            + '<div class="dialog-head"><h2 id="case-close-dialog-title" tabindex="-1">Close case</h2>'
            + '<button type="button" class="dialog-close" data-dialog-close aria-label="Close dialog">x</button></div>'
            + '<form method="post" action="/closure?handler=Close"><input type="hidden" name="id" value="case">'
            + '<input type="hidden" name="expectedVersion" value="' + state.version + '">'
            + '<input type="hidden" name="operationKey" value="close-' + state.version + '">'
            + '<input type="hidden" name="view" value=""><input type="hidden" name="section" value="overview">'
            + '<div class="dialog-body stack"><div class="field"><label class="req" for="case-close-outcome">Outcome</label>'
            + '<select id="case-close-outcome" name="outcome" required data-dialog-initial-focus><option value=""></option>'
            + '<option value="PrincipalCancelled">Principal cancelled</option>'
            + '<option value="CollisionEngineersRejected">Collision Engineers rejected</option></select></div>'
            + '<div class="field"><label class="req" for="case-close-reason">Reason for action</label>'
            + '<textarea id="case-close-reason" name="reason" rows="3" required maxlength="500"></textarea></div>'
            + '<div data-close-email-principal="CollisionEngineersRejected"><label class="check">'
            + '<input type="checkbox" name="emailPrincipal" value="true" checked /> E-mail the Principal</label></div></div>'
            + '<div class="dialog-foot"><button type="button" class="btn" data-dialog-close>Cancel</button>'
            + '<button type="submit" id="close-case" data-busy-label="Closing…" class="btn btn--danger btn--danger-solid">Close case</button></div>'
            + '</form></section></div>';
    }
    // The outcome chosen and the reason written, as the dialog requires both.
    function choose(outcome) {
        var list = document.getElementById('case-close-outcome'); list.value = outcome;
        list.dispatchEvent(new Event('change', { bubbles: true }));
        document.getElementById('case-close-reason').value = 'Not for us.';
    }
    // The check's empty shell (_CaseDialogs) and a composer with one field and Cancel.
    function caseDialogs() {
        if (closing) { return closeCaseDialog(); }
        if (registering) { return registrationQuestion(); }
        if (!reportCheck) { return chaseDialog(); }
        return chaseDialog() + '<div class="dialog-backdrop" data-dialog="case-alert-check-dialog" hidden></div>'
            + '<div class="dialog-backdrop" data-dialog="case-send-report-dialog" hidden><section class="dialog" role="dialog" aria-modal="true">'
            + '<input id="composer-subject"><button type="button" data-dialog-close>Cancel</button></section></div>';
    }
    // The check's read as _CaseAlertCheck draws it: nothing with no alert standing.
    function checkFragment() {
        if (!standing.length) { return ''; }
        return '<section class="dialog" role="dialog" aria-modal="true" aria-labelledby="case-alert-check-dialog-title"><div class="dialog-head">'
            + '<h2 id="case-alert-check-dialog-title" tabindex="-1" data-dialog-initial-focus>Check the Case alerts</h2>'
            + '<button type="button" class="dialog-close" data-dialog-close aria-label="Close dialog">x</button></div>'
            + '<div class="dialog-body stack"><ul class="alert-check-list">' + standing.map(function (words) {
                return '<li class="notice notice--warning"><p class="alert-popup-text">' + words + '</p>'
                    + '<p class="alert-check-by">Raised by A Engineer · 01 Dec 2026 09:45</p></li>';
            }).join('') + '</ul></div><div class="dialog-foot"><button type="button" class="btn" data-dialog-close id="go-back">Go back</button>'
            + '<button type="button" class="btn btn--primary" data-alert-check-go></button></div></section>';
    }
    // One wording block as _CaseReport draws it: its controls named and ided by the slot the Case's order
    // gives it, the heading and sentence it was composed with on the row, the heading and the wording as
    // the Case holds them in its controls, and the buttons that move it.
    function wordingRow(slot, key, heading, title, composed, text) {
        var name = 'wordingEdits[' + slot + ']', id = 'f-wording-' + slot;
        return '<div class="wb" data-wording-row data-wording-block="' + key + '" data-wording-composed="' + composed + '" data-wording-heading="' + heading + '">'
            + '<input type="hidden" name="' + name + '.Key" value="' + key + '" form="case-edit-form" data-wording-key>'
            + '<input type="hidden" name="' + name + '.Order" value="' + slot + '" form="case-edit-form" data-wording-order>'
            + '<input id="' + id + '-title" class="fi wbt" name="' + name + '.Title" value="' + title + '" form="case-edit-form">'
            + '<button type="button" data-wording-up>Up</button><button type="button" data-wording-down>Down</button>'
            + '<textarea id="' + id + '-text" name="' + name + '.Text" form="case-edit-form" data-wording-text>' + text + '</textarea></div>';
    }
    // The chosen guide card (_CaseValuation) and the valuation calculator's two Other rows as
    // _CaseValuationCalculation draws them: an Other row the Case records is drawn first, and one still
    // short of its name or amount is drawn blank.
    function calculator() {
        return '<div class="valuation-card entry" data-valuation-entry="cazana" data-valuation-source-card="Cazana" data-valuation-card="cazana"'
            + ' data-retail="' + state.cazana.retail + '" data-trade="' + state.cazana.trade + '">'
            + '<input id="f-valuation-cazana-retail" name="guideEntries[1].RetailValue" form="case-edit-form" value="' + state.cazana.retail + '" data-valuation-retail>'
            + '<input id="f-valuation-cazana-trade" name="guideEntries[1].TradeValue" form="case-edit-form" value="' + state.cazana.trade + '" data-valuation-trade>'
            + '<button type="button" id="get-cazana" data-valuation-get data-valuation-url="/case?handler=GetValuation">Get valuation</button>'
            + '<div class="notice notice--danger" data-valuation-notice hidden><span data-valuation-unavailable>Cazana valuation is unavailable.</span><span data-valuation-refused hidden></span></div>'
            + '<div class="notice notice--info" data-valuation-needs-retail hidden>Enter the retail value on this card to use it.</div></div>'
            + '<input type="hidden" name="selection.Opening" value="' + state.opening + '" form="case-edit-form" data-carry-forward>'
            + '<input type="hidden" name="selection.Use" value="true" form="case-edit-form" disabled data-valuation-use-input>'
            + '<div class="valuation-card entry sel" data-valuation-card="v1" data-valuation-source-card="Glass" data-retail="10000">'
            + '<input type="radio" name="selection.GuideValuationId" value="v1" form="case-edit-form" checked data-valuation-basis data-source-name="Glass\\'s"></div>'
            + '<div class="valuation-calc" data-valuation-calc data-valuation-form="true" data-preview-url="/case?handler=PreviewValuation"'
            + ' data-text-preview-failed="The calculation could not be updated."><div data-valuation-adds>'
            + [0, 1].map(function (at) {
                var recorded = state.others[at];
                return '<div class="add add--custom" data-valuation-add="' + at + '" data-valuation-other>'
                    + '<input type="checkbox" name="selection.AdditionSelected" value="' + at + '" form="case-edit-form" id="f-valuation-add-' + at + '"'
                    + (recorded ? ' checked' : '') + ' data-preset-toggle data-valuation-input>'
                    + '<input type="text" name="selection.AdditionLabel" form="case-edit-form" value="' + (recorded ? recorded.label : '') + '" data-valuation-input>'
                    + '<input class="amt" type="number" name="selection.AdditionAmount" form="case-edit-form" value="' + (recorded ? recorded.amount : '') + '" data-valuation-input></div>';
            }).join('') + '</div><div data-valuation-preview-host></div></div>';
    }
    // The Repair Spec as _CaseEstimate draws it while editing: the identities a commit carries forward,
    // the More menu, the spec tabs, and the grid of lines with the blank line's template and Delete all.
    function estimate() {
        return '<input type="hidden" name="estimateLineIds" value="" form="case-edit-form" disabled data-carry-forward data-estimate-line-ids>'
            + '<input type="hidden" name="estimateWritten" value="" form="case-edit-form" disabled data-carry-forward data-estimate-written>'
            + '<details class="menu" data-menu data-estimate-more><summary>More</summary><div class="menu-body"><a href="/case?section=estimate&estimate=new">New repair spec</a></div></details>'
            + '<div class="estimate-tabs" role="tablist" data-estimate-tabs>'
            + '<a class="estimate-tab" role="tab" id="spec-e1" href="/case?section=estimate&estimate=E1" aria-selected="true" data-estimate-tab="E1">Repairer</a>'
            + '<a class="estimate-tab" role="tab" id="spec-e2" href="/case?section=estimate&estimate=E2" aria-selected="false" data-estimate-tab="E2">Engineer</a></div>'
            + '<div class="stack" data-estimate-form data-line-removed-label="Line removed" data-lines-removed-label="lines removed">'
            + (params.get('lost-estimate') === '1' ? '<input name="estimateName" value="' + state.estimateName + '" form="case-edit-form">'
                + '<input type="hidden" name="estimateLabourRate" value="' + state.labourRate + '" form="case-edit-form">' : '')
            + '<input type="hidden" name="estimateId" value="E1" form="case-edit-form">'
            + '<template data-estimate-line-template>' + lineRow(null, 0) + '</template>'
            + '<table><tbody data-estimate-grid-body>' + state.lines.map(lineRow).join('') + '</tbody></table>'
            + '<button type="submit" name="clearLines" value="true" form="case-edit-form" data-estimate-delete-all data-undo-label="Undo">Delete all lines</button></div>';
    }
    function lineRow(line, index) {
        return '<tr' + (line ? ' data-estimate-line' : ' class="phantom" data-estimate-phantom') + '><td>'
            + '<input type="hidden" name="lineId" value="' + (line ? line.id : '') + '" form="case-edit-form">'
            + '<select name="lineOperation" form="case-edit-form"><option value="Replace"' + (line && line.operation !== 'Repair' ? ' selected' : '') + '>Replace</option>'
            + '<option value="Repair"' + (line && line.operation === 'Repair' ? ' selected' : '') + '>Repair</option></select></td>'
            + '<td><input name="lineDescription" form="case-edit-form" value="' + (line ? line.text : '') + '"></td>'
            + '<td><button type="submit" class="del" name="removeLine" value="' + (line ? index : '') + '" form="case-edit-form" aria-label="Remove this line">×</button></td></tr>';
    }
    function deleteLinesDialog() {
        return '<div id="delete-lines-dialog" class="dialog-backdrop" data-dialog="delete-lines-dialog" hidden><section class="dialog" role="alertdialog" aria-modal="true">'
            + '<p><span data-delete-lines-count></span> lines</p><button type="button" data-dialog-close>Cancel</button>'
            + '<button type="button" data-delete-lines-confirm data-dialog-close>Delete all lines</button></section></div>';
    }
    // One image tile in Files as _CaseImages draws it: the preparation the Case holds, the rotate button
    // and the tag picker (_CaseImageTagPicker) with its New tag box.
    function imageTile() {
        var ids = Object.keys(state.images);
        var inReport = ids.filter(function (id) { return state.images[id].inReport; })
            .sort(function (x, y) { return state.images[x].order - state.images[y].order; });
        return '<div data-image-grid data-evidence-set>' + inReport.concat(ids.filter(function (id) { return inReport.indexOf(id) < 0; })).map(function (id) {
            var image = state.images[id];
            return '<div data-image-tile="' + id + '" data-preparation-card data-preparation-occurrence="' + id + '" data-preparation-version="' + image.version + '"'
                + ' data-preparation-rotation="' + image.rotation + '" data-preparation-in-report="' + (image.inReport ? 'true' : 'false') + '"'
                + (image.inReport ? ' data-preparation-order="' + image.order + '"' : '') + '>'
                + (manyImages ? '<a href="data:image/png;base64,iVBORw0KGgo=" data-evidence-item data-evidence-preparation-occurrence="' + id
                    + '" data-media-type="image/png" data-file-name="Image ' + id + '">View</a>' : '')
                + (manyImages ? '<form method="post" action="/case?handler=SetImageInReport" data-image-in-report-form="' + id + '" data-document-action>'
                + '<input type="hidden" name="__RequestVerificationToken" value="token"><input type="hidden" name="id" value="case">'
                + '<input type="hidden" name="occurrenceId" value="' + id + '"><input type="hidden" name="inReport" value="' + !image.inReport + '">'
                + '<input type="hidden" name="expectedVersion" value="' + state.version + '"><input type="hidden" name="operationKey" value="report-' + id + '-' + state.version + '">'
                + '<input type="hidden" name="editLeaseToken" value="' + state.lease + '"><input type="hidden" name="view" value="inspection">'
                + '<button type="submit" id="report-' + id + '" data-image-in-report aria-pressed="' + image.inReport + '">In report</button></form>' : '')
                + '<button type="button" data-preparation-rotate="90">Rotate</button>'
                + '<input type="number" id="image-order-' + id + '" data-preparation-order value="' + (image.inReport ? image.order : '') + '">'
                + '<form method="post" action="/case?handler=TagImage" data-document-action>'
                + '<input type="hidden" name="editLeaseToken" value="' + state.lease + '"><input type="hidden" name="occurrenceId" value="' + id + '">'
                + '<button type="submit" id="tag-image-' + id + '">Tag</button></form>'
                + (id !== 'occ1' ? '' : '<details class="tag-picker" data-tag-picker data-menu><summary>Tag</summary><div class="tag-picker-body">'
                    + '<form method="post" class="tag-picker-new" action="/case?handler=CreateTag" data-document-action>'
                    + '<input type="hidden" name="editLeaseToken" value="' + state.lease + '">'
                    + '<label for="tag-name-occ1">Name</label><input id="tag-name-occ1" name="name" placeholder="New tag"><button type="submit">Create</button></form>'
                    + '</div></details>')
                + '</div>';
        }).join('') + '</div>';
    }
    // The viewer's real hooks: its checkbox reaches the tile's form through production JavaScript.
    function viewerFixture() {
        if (!manyImages) { return ''; }
        return '<div data-case-viewer hidden tabindex="-1"><span data-viewer-name></span><span data-viewer-tag></span><span data-viewer-position></span>'
            + '<div data-viewer-view-tools><button data-viewer-rotate>Rotate</button><button data-viewer-zoom><span data-viewer-zoom-label>Zoom</span></button>'
            + '<button data-viewer-crop>Crop</button><a data-viewer-download><span data-viewer-download-label>Download</span></a>'
            + '<label data-viewer-in-report-wrap><input id="viewer-report" type="checkbox" data-viewer-in-report>In report</label></div>'
            + '<div data-viewer-crop-tools><span data-viewer-crop-status></span><select data-viewer-aspect><option value="free">Free</option></select>'
            + '<button data-viewer-crop-rotate="90">Rotate</button><button data-viewer-crop-full>Full</button><button data-viewer-crop-reset>Reset</button>'
            + '<button data-viewer-crop-save>Save</button><button data-viewer-crop-cancel>Cancel</button></div>'
            + '<button data-viewer-close>Close</button><button data-viewer-prev>Previous</button><button data-viewer-next>Next</button>'
            + '<div data-viewer-stage><img data-viewer-image><iframe data-viewer-document></iframe><video data-viewer-video></video></div>'
            + '<div data-viewer-strip></div></div>';
    }
    function placeholder(key) {
        return '<section class="record-section panel section-placeholder"' + attributes(key) + ' data-lazy="' + key + '"></section>';
    }
    // The ribbon's two halves: Done ends the edit session; Actions holds an action that posts in place.
    function ribbon() {
        return '<div data-case-ribbon-facts></div>'
            + '<div data-case-ribbon-actions><span data-lease-line hidden data-lease-saving-text="Saving" data-lease-saved-text="Saved"></span>'
            + (editing ? '<form method="post" action="/case?handler=ReleaseLease" id="case-finish-editing-form" data-case-done-form hidden></form>'
                + '<button type="submit" form="case-finish-editing-form" data-case-done>Done</button>' : '<form method="post" action="/case?handler=BeginEdit"><button type="submit" data-case-edit> Edit </button></form>')
            + (editing && leaseFixture ? '<form method="post" action="/case?handler=HeartbeatLease" data-case-heartbeat data-heartbeat-seconds="60" hidden>'
                + '<input type="hidden" name="editLeaseToken" value="' + state.lease + '"></form>'
                + '<form method="post" action="/case?handler=ReleaseLeaseBeacon" data-case-release-beacon data-case-id="case" hidden>'
                + '<input type="hidden" name="editLeaseToken" value="' + state.lease + '"></form>' : '')
            + '<details class="menu" data-menu data-case-actions><summary>Actions</summary><div class="menu-body">'
            + '<form method="post" action="/case?handler=Hold"><button type="submit" data-hold>Place on Hold</button></form>'
            + (urgency && urgencyAvailable ? urgencyForm() : '')
            + (urgency ? '<button type="button" data-case-alerts-menu-item>Alerts</button>' : '')
            + (chasing ? '<button type="button" data-dialog-open="case-chase-dialog" data-record-chase>Record chase</button>' : '')
            + (closing ? '<button type="button" class="btn btn--danger" data-dialog-open="case-close-dialog">Close case</button>' : '')
            + '</div></details></div>';
    }
    // A phone's section button as Details.cshtml draws it: hidden until the script shows it, and not
    // drawn at the widths these scenarios use.
    function sectionButton(current) {
        return '<button type="button" class="btn section-menu" aria-expanded="false" aria-controls="case-section-nav" data-section-menu hidden>'
            + '<span class="sr-only">Case sections</span><span data-section-menu-name>' + current + '</span>'
            + '<svg class="icon" aria-hidden="true"></svg></button>';
    }
    function aside() {
        return '<div data-case-aside>' + pinnedCard()
            + '<a id="blocker-claim" href="/case?section=claim" data-section-jump="claim" data-section-field="claim-number">Claim number</a> '
            + '<a id="blocker-incident" href="/case?section=claim" data-section-jump="claim" data-section-field="incident-date">Incident date</a> '
            + '<a id="blocker-retail" href="/case?section=valuation" data-section-jump="valuation" data-section-field="retail-trade">Retail/Trade</a>'
            + (reportCheck ? '<button type="button" id="send-next" data-alert-check="Send report" data-dialog-open="case-send-report-dialog">Report</button>' : '')
            + '<section class="panel report-not-ready" data-report-not-ready><div class="panel-body"><div class="tall">Outstanding</div></div></section>'
            + '<div class="tall"></div></div>';
    }
    function record(commit) {
        return '<article' + (editing ? ' class="is-editing"' : '') + ' data-case-record data-case-version="' + state.version + '" data-case-editing="' + (editing ? 'true' : 'false') + '"'
            + ' data-section-current="' + (addressed || 'overview') + '"' + (commit ? " data-editor-commit='" + JSON.stringify(commit) + "'" : '') + '>';
    }
    function page() {
        var current = parentOf[addressed] || addressed || 'overview';
        return '<div data-case-notices>' + pinNotice + '</div>'
            + '<template data-saved-not-refreshed><div class="notice notice--warning" role="status" data-not-refreshed>'
            + '<span>Your change was saved, but the page could not be refreshed. Reload the page to see it.</span></div></template>'
            + record()
            + '<div data-sticky-block>' + ribbon() + '<div class="section-row">' + sectionButton(current) + '<nav id="case-section-nav" data-section-nav>'
            + order.filter(function (key) { return !parentOf[key]; }).map(function (key) {
                return '<a href="/case?section=' + key + '" data-section-link="' + key + '" aria-current="' + (key === current ? 'true' : 'false') + '"><span>' + key + '</span></a>';
            }).join(' ') + '</nav></div></div>'
            + '<div id="case-main">' + order.map(function (key) { return deferred(key) ? placeholder(key) : body(key); }).join('') + '</div>'
            + aside() + '</article><div data-case-viewer-host>' + viewerFixture() + '</div><div data-case-dialogs>' + caseDialogs() + '</div><div class="toast-region" data-toast-region></div>'
            + (closing ? '<div data-mail-dialog-root data-mail-return-case="case"></div>' : '');
    }
    // What the server answers a commit with (_CaseCommitResult): the wrapper that confirms it,
    // the swap roots, the Save form and the Repair Spec's line identities the next commit carries
    // forward, and Files only when the commit recorded a rotation.
    function answer(commit, notice, files, writtenEstimate) {
        return '<div data-case-notices>' + (notice || '') + '</div>' + record(commit) + ribbon() + saveForm()
            + (editing ? '<input type="hidden" name="estimateLineIds" value="' + (commit ? state.identities : '') + '" form="case-edit-form" disabled data-carry-forward data-estimate-line-ids>'
                + '<input type="hidden" name="estimateWritten" value="' + (writtenEstimate || '') + '" form="case-edit-form" disabled data-carry-forward data-estimate-written>' : '')
            + aside() + '</article>' + (files ? body('files') : '') + '<div data-case-dialogs>' + caseDialogs() + '</div>';
    }
    document.write(page());
    // Every answer is local. One held (holding[key]) waits for release(key): a section by its key, the
    // commit as 'save', the catch up as 'page'.
    window.fetch = function (url, options) {
        url = String(url); options = options || {};
        var entry = { type: 'fetch', url: url }; trace.push(entry);
        var key = 'page', status = 200, text, answered = location.href;
        var section = /\\/Section\\?section=([a-z-]+)/.exec(url);
        // The layout polls on load and visibility changes. Counting that poll as a Case read
        // gave saves a fictitious extra GET and consumed failures and holds meant for the Case.
        if (url === '/maintenance/shutdown-status') {
            return Promise.resolve(new Response(null, { status: 204 }));
        }
        if (section) {
            key = section[1]; entry.section = key; entry.lease = (options.headers || {})['X-Pegasus-Edit-Lease'] || '';
            if (failing[key]) { status = 500; text = ''; } else { text = key === 'alert-check' ? checkFragment() : body(key); }
        } else if (url.indexOf('handler=SetCaseUrgency') >= 0) {
            key = 'urgency';
            entry.urgency = { value: options.body.get('isUrgent'), version: options.body.get('expectedVersion'),
                operationKey: options.body.get('operationKey') };
            urgent = options.body.get('isUrgent') === 'true';
            text = page();
        } else if (url.indexOf('handler=PinCaseNote') >= 0) {
            key = 'pin';
            var noteId = options.body.get('noteId'), pin = options.body.get('pinned') === 'true';
            entry.pin = noteId + (pin ? ' pinned' : ' unpinned') + ' ' + options.body.get('operationKey');
            pinned = pinned.filter(function (id) { return id !== noteId; });
            if (pin) { pinned.unshift(noteId); }
            pinNotice = '<div class="notice notice--success" data-confirmation><span>' + (pin ? 'Note pinned to sidebar.' : 'Note unpinned.') + '</span></div>';
            text = page(); pinNotice = '';
            answered = location.origin + '/case?handler=PinCaseNote';
        } else if (url.indexOf('handler=RecordManualChase') >= 0) {
            key = 'chase'; entry.chase = options.body.get('recipient'); text = page();
        } else if (url.indexOf('handler=RequestVehicleLookup') >= 0) {
            key = 'lookup'; entry.lookup = options.body.get('registration'); text = page();
        } else if (url.indexOf('handler=HeartbeatLease') >= 0) {
            key = 'heartbeat'; entry.beatLease = options.body.get('editLeaseToken');
            status = editing && entry.beatLease === state.lease ? 200 : 409;
            entry.beatStatus = status;
            text = JSON.stringify({ version: state.version });
        } else if (url.indexOf('handler=ReleaseLease') >= 0) {
            key = 'release'; editing = false; text = page();
        } else if (url.indexOf('handler=BeginEdit') >= 0) {
            key = 'edit'; editing = true; state.lease = 'lease-' + state.version; text = page();
        } else if (url.indexOf('handler=SaveReceipt') >= 0) {
            key = 'receipt'; entry.receipt = true;
            text = JSON.stringify({ operationKey: options.body.get('operationKey'),
                version: window.receiptVersion || null, nextOperationKey: 'fresh-after-miss' });
            if (failing.receipt) { status = 503; text = ''; }
            if (window.receiptStatus) { status = window.receiptStatus; }
            if (window.signIn) { answered = location.origin + '/sign-in'; }
        } else if (url.indexOf('handler=Save') >= 0) {
            key = 'save'; entry.save = true; entry.operationKey = options.body.get('operationKey'); entry.estimatePosted = options.body.has('estimateName'); entry.queuedDamage = options.body.get('queuedDamage');
            entry.expected = options.body.get('expectedVersion');
            entry.saveLease = options.body.get('editLeaseToken');
            if (registering) {
                entry.registration = options.body.get('vehicleRegistration');
                entry.confirmed = options.body.get('confirmRegistrationChange') === 'true';
                // An accepted change is answered with the receipt alone, so the page reads the Case again.
                if (entry.confirmed) { state.registration = entry.registration; state.make = ''; window.separateAck = true; }
            }
            if (window.saveNeverArrived) {
                window.saveNeverArrived = false; entry.notSent = true;
                return Promise.reject(new Error('offline'));
            }
            if (options.body.has('vehicleMileage')) {
                entry.mileage = { typed: options.body.get('mileageTyped'), source: options.body.get('mileageSourceId'),
                    value: options.body.get('vehicleMileage'), unit: options.body.get('vehicleMileageUnit') };
            }
            entry.wording = Array.from(options.body.keys()).some(function (name) { return name.indexOf('wordingEdits[') === 0; });
            // What the commit sent for each block's heading and wording, as the Save reads it, by the
            // key posted beside them.
            var posted = options.body, slots = {};
            entry.blocks = {};
            Array.from(posted.keys()).forEach(function (name) {
                var field = /^wordingEdits\\[(\\d)\\]\\.(Title|Text)$/.exec(name);
                if (field) {
                    var block = posted.get('wordingEdits[' + field[1] + '].Key');
                    slots[block] = field[1];
                    entry.blocks[block + field[2]] = posted.get(name);
                }
            });
            // The Repair Spec's lines as posted, a rotation staged on the image, the Other rows.
            var lineIds = posted.getAll('lineId'), lineTexts = posted.getAll('lineDescription');
            var operations = posted.getAll('lineOperation');
            entry.postedLines = lineTexts.map(function (lineText, i) {
                return { text: lineText, id: lineIds[i] || '', operation: operations[i] };
            }).filter(function (row) { return row.text.trim(); });
            var known = state.lines.map(function (line) { return line.id; });
            var rotation = posted.get('preparationEdits[0].Rotation');
            if (rotation !== null) { entry.rotation = Number(rotation); }
            // Every image edit posted, read by its occurrence: place, the version it expected, a turn.
            var imageEdits = [];
            for (var at = 0; posted.has('preparationEdits[' + at + '].OccurrenceId'); at++) {
                var field = 'preparationEdits[' + at + '].';
                imageEdits.push({ id: posted.get(field + 'OccurrenceId'), order: posted.get(field + 'Order'),
                    expected: Number(posted.get(field + 'ExpectedPreparationVersion')), rotation: Number(posted.get(field + 'Rotation')) });
            }
            entry.edits = imageEdits.map(function (edit) {
                return edit.id + ':' + edit.order + '@' + edit.expected + (edit.rotation ? 'r' + edit.rotation : '');
            }).sort().join(',');
            var forcedRefusal = window.refuseNextSave ? (window.refuseNextSave = false, 'A field could not be saved.') : null;
            var refusal = forcedRefusal
                || (entry.wording && !reportReady
                    // Nothing in a save carrying wording lands while the report is not ready.
                    ? wordingRefusal
                    // Estimates.ApplyEditorEvidence: a line the save names that the Case no longer has.
                    : lineIds.some(function (id) { return id && known.indexOf(id) < 0; }) ? 'An estimate line changed before this edit was saved.'
                    : imageEdits.some(function (edit) { return state.images[edit.id] && edit.expected !== state.images[edit.id].version; }) ? 'The image changed before this edit was saved.'
                    : null);
            entry.refused = !!refusal;
            if (entry.refused) {
                text = answer(null, '<div class="notice" role="alert"><span>' + refusal + '</span></div>');
            } else {
                var commit = { editor: 'case-edit-form', operationKey: posted.get('operationKey'),
                    expectedVersion: Number(posted.get('expectedVersion')), version: ++state.version };
                state.lease = 'lease-' + state.version; state.reference = posted.get('reference');
                // Blank is no change: the block keeps its composed sentence and standard heading. The
                // blocks take the order the commit gives them.
                if (entry.wording) {
                    state.wording = posted.get('wordingEdits[' + slots.nature + '].Text') || 'Composed.';
                    state.heading = posted.get('wordingEdits[' + slots.nature + '].Title') || 'Nature of Incident';
                    state.order.sort(function (a, b) {
                        return Number(posted.get('wordingEdits[' + slots[a] + '].Order')) - Number(posted.get('wordingEdits[' + slots[b] + '].Order'));
                    });
                }
                // EstimatePolicy.IsUnchanged keeps an untouched spec's ids. Replacing them on every
                // Case save made a lost answer retire lines that the server would still accept.
                var writtenEstimate = '';
                if (posted.has('estimateId')) {
                    writtenEstimate = posted.get('estimateId') || 'E1';
                    var changed = entry.postedLines.length !== state.lines.length || entry.postedLines.some(function (line, i) {
                        return line.id !== state.lines[i].id || line.text !== state.lines[i].text
                            || line.operation !== (state.lines[i].operation || 'Replace');
                    });
                    if (posted.has('estimateName')) {
                        changed = changed || posted.get('estimateName') !== state.estimateName || posted.get('estimateLabourRate') !== state.labourRate;
                        state.estimateName = posted.get('estimateName');
                        state.labourRate = posted.get('estimateLabourRate');
                    }
                    var identities = [];
                    state.lines = [];
                    lineTexts.forEach(function (lineText, row) {
                        if (!lineText.trim()) { return; }
                        var id = changed ? 'L' + ++state.lineSeq : lineIds[row];
                        state.lines.push({ id: id, text: lineText, operation: operations[row] });
                        identities.push(row + ':' + id);
                    });
                    state.identities = identities.join(' ');
                    entry.writtenLines = state.lines.slice();
                }
                imageEdits.forEach(function (edit) {
                    var image = state.images[edit.id];
                    image.rotation = edit.rotation; image.version++;
                    if (image.inReport && edit.order !== '') { image.order = Number(edit.order); }
                });
                // An Other row is recorded once it is ticked, named and above zero; a calculation
                // that changed is recorded when Core can work it out.
                if (posted.has('selection.AdditionLabel')) {
                    var ticked = posted.getAll('selection.AdditionSelected'), amounts = posted.getAll('selection.AdditionAmount');
                    var others = posted.getAll('selection.AdditionLabel').map(function (label, at) {
                        return ticked.indexOf(String(at)) >= 0 && label.trim() && Number(amounts[at]) > 0 ? { label: label, amount: amounts[at] } : null;
                    }).filter(Boolean);
                    if (JSON.stringify(others) !== JSON.stringify(state.others) && calculable) { state.opening = 'calc-' + state.version; }
                    state.others = others;
                }
                // A guide card records what was entered on it; a blank card records nothing.
                if (posted.get('guideEntries[1].RetailValue') || posted.get('guideEntries[1].TradeValue')) {
                    state.cazana = { retail: posted.get('guideEntries[1].RetailValue'), trade: posted.get('guideEntries[1].TradeValue') };
                }
                text = answer(commit, null, rotation !== null, writtenEstimate);
                if (window.separateAck) {
                    window.separateAck = false; entry.separateAck = true;
                    text = JSON.stringify({ editor: commit.editor, operationKey: commit.operationKey, expectedVersion: commit.expectedVersion,
                        version: commit.version, leaseToken: state.lease, nextOperationKey: 'ack-next', editing: true,
                        estimateLineIdentities: state.identities, writtenEstimateId: writtenEstimate, bankError: window.bankError });
                }
                if (window.loseSaveAnswer) {
                    window.loseSaveAnswer = false; window.receiptVersion = commit.version;
                    entry.answerLost = true;
                    return Promise.reject(new Error('offline'));
                }
            }
            answered = location.origin + '/case?handler=Save';
        } else if (url.indexOf('handler=SetImageInReport') >= 0) {
            key = 'in-report';
            var occurrence = options.body.get('occurrenceId');
            var selected = state.images[occurrence];
            entry.report = { method: options.method, id: occurrence, inReport: options.body.get('inReport'),
                lease: options.body.get('editLeaseToken'), version: options.body.get('expectedVersion'),
                operationKey: options.body.get('operationKey'), view: options.body.get('view') };
            selected.inReport = options.body.get('inReport') === 'true';
            selected.order = selected.inReport ? Object.keys(state.images).length : null;
            selected.version++;
            state.version++; state.lease = 'lease-' + state.version;
            text = page();
        } else if (url.indexOf('handler=TagImage') >= 0) {
            // An Overview or Close-up tag moves the Case's version and not the image's preparation version
            // (EfDocumentCustodyStore tags), and may change the places the grid prints (tagPlaces: id to
            // place). A Third party or Reflection tag that takes an image out of the report (tagRemoves: id)
            // advances that image's preparation version and clears its place (SetInReport). The Case version
            // is not modelled here. The answer draws the whole grid.
            key = 'tag'; entry.tag = true;
            if (urgency) { state.version++; state.lease = 'lease-' + state.version; }
            Object.keys(window.tagPlaces || {}).forEach(function (id) { state.images[id].order = tagPlaces[id]; });
            if (window.tagRemoves) {
                var removed = state.images[tagRemoves];
                removed.inReport = false; removed.order = null; removed.version++;
            }
            text = page();
        } else if (url.indexOf('handler=GetValuation') >= 0) {
            key = 'get';
            text = JSON.stringify(getAnswer === 'ok' ? { status: 'ok', retail: 9000, trade: 8000 }
                : { status: 'not_valued', message: 'Cazana cannot value this vehicle: it holds no data for its registration.' });
        } else if (url.indexOf('handler=PreviewValuation') >= 0) {
            key = 'preview';
            if (previewFails) { status = 500; text = ''; }
            else if (!calculable) { text = '<div class="notice notice--danger" role="alert" data-valuation-error>The deductions exceed the value.</div>'; }
            else { text = '<span hidden data-valuation-proposal="9100.00" data-valuation-vat-amount="" data-valuation-ptl-amount=""></span>'; }
        } else if (url.indexOf('handler=Close') >= 0) {
            // Close case answered in place: the server redirects to the Case.
            key = 'close';
            entry.close = options.body.get('outcome') + (options.body.has('emailPrincipal') ? ' e-mail' : '');
            text = page(); answered = location.origin + '/case?section=overview';
        } else if (url.indexOf('/Inbox/') >= 0) {
            // The e-mail dialogue's read, which draws nothing here.
            key = 'mail'; entry.mail = url; text = '';
        } else {
            entry.page = true;
            if (window.pageStatus) { status = window.pageStatus; }
            else if (failing.page || window.failPageReads > 0) {
                if (window.failPageReads > 0) { window.failPageReads--; }
                status = 500; text = '';
            } else {
                var beforeAddress = addressed;
                var pageSection = new URL(url, location.href).searchParams.get('section');
                if (pageSection) { addressed = pageSection; }
                text = page(); addressed = beforeAddress;
            }
        }
        var response = { ok: status === 200, status: status, redirected: false, url: answered,
            headers: { get: function (name) {
                if (name === 'X-Pegasus-Save-Conflict') { return entry.refused && window.saveConflict ? 'true' : null; }
                return entry.separateAck ? 'application/json' : 'text/html';
            } }, text: function () {
                if (entry.page && window.stallPageBody) {
                    return new Promise(function (_, reject) {
                        options.signal.addEventListener('abort', function () {
                            entry.aborted = true;
                            reject(new DOMException('Aborted', 'AbortError'));
                        });
                    });
                }
                if (key === 'save' && urgency) {
                    var parsed = new DOMParser().parseFromString(text, 'text/html');
                    parsed.querySelector('#case-urgency-form').outerHTML = urgencyForm();
                    return Promise.resolve('<!doctype html>' + parsed.documentElement.outerHTML);
                }
                return Promise.resolve(text);
            },
            json: function () { return Promise.resolve(JSON.parse(text)); } };
        if (holding[key]) {
            return new Promise(function (resolve, reject) {
                (held[key] = held[key] || []).push(function () { resolve(response); });
                // As a real fetch does, an abandoned read of the alerts rejects.
                if (options.signal) {
                    options.signal.addEventListener('abort', function () { reject(new DOMException('Aborted', 'AbortError')); });
                }
            });
        }
        return Promise.resolve(response);
    };
    function release(key) {
        var waiting = held[key] || []; held[key] = []; holding[key] = false;
        waiting.forEach(function (go) { go(); });
        return waiting.length;
    }
    // Every scroll the page's script asks for is counted. drag() moves the page as a scrollbar drag
    // does: at once, with no wheel, pointer or key event, and uncounted.
    var realScrollTo = window.scrollTo;
    ['scrollTo', 'scrollBy'].forEach(function (name) {
        var real = window[name];
        window[name] = function () { trace.push({ type: 'scroll', by: name }); return real.apply(window, arguments); };
    });
    var realIntoView = Element.prototype.scrollIntoView;
    Element.prototype.scrollIntoView = function () { trace.push({ type: 'scroll', by: 'scrollIntoView' }); return realIntoView.apply(this, arguments); };
    function drag(top) { realScrollTo.call(window, { top: top, behavior: 'instant' }); }
    function press(selector) { document.querySelector(selector).click(); }
    function pick(id) { var list = document.getElementById('edit-mileage-source'); list.value = id; list.dispatchEvent(new Event('change', { bubbles: true })); }
    function edit(value) { var input = document.getElementById('reference'); input.value = value; input.dispatchEvent(new Event('change', { bubbles: true })); }
    // A wording block's heading or wording, found by its block: its ids follow the slot it is drawn in.
    function wordingControl(key, part) {
        return document.querySelector('[data-wording-block="' + key + '"] ' + (part === 'title' ? 'input.wbt' : '[data-wording-text]'));
    }
    // The Engineer types in the wording block and leaves the panel, which commits it.
    function type(value, key, part) {
        var text = wordingControl(key || 'nature', part); text.value = value;
        text.dispatchEvent(new Event('input', { bubbles: true }));
        text.dispatchEvent(new FocusEvent('focusout', { bubbles: true, relatedTarget: null }));
    }
    // A part of the page is marked as drawn; drawn() is true once a redraw has replaced it.
    function mark(selector) { document.querySelector(selector).setAttribute('data-drawn-before', ''); }
    function drawn(selector) { var part = document.querySelector(selector); return !!part && !part.hasAttribute('data-drawn-before'); }
    // A key pressed on the control that has focus.
    function pressKey(name) { document.activeElement.dispatchEvent(new KeyboardEvent('keydown', { key: name, bubbles: true, cancelable: true })); }
    function lines() {
        return Array.prototype.map.call(document.querySelectorAll('[data-estimate-grid-body] tr[data-estimate-line]'), function (row) {
            return row.querySelector('input[name="lineDescription"]').value;
        });
    }
    function saved() { return trace.filter(function (entry) { return entry.save; }); }
    // For each Tab pressed, whether the page itself held it (heard after the page's own listeners).
    window.heldTabs = [];
    window.addEventListener('keydown', function (event) { if (event.key === 'Tab') { heldTabs.push(event.defaultPrevented); } });
    // A press as a person makes it: the control has focus when it is clicked.
    function activate(selector) { var control = document.querySelector(selector); control.focus(); control.click(); }
    function shown(name) { var dialog = document.querySelector('[data-dialog="' + name + '"]'); return !!dialog && !dialog.hidden; }
    // The pinned card's notes, each toast as it reads, the pin posts made and where focus stands.
    function pins() {
        var notices = document.querySelector('[data-case-notices]');
        return {
            card: Array.prototype.map.call(document.querySelectorAll('[data-pinned-note]'), function (item) { return item.getAttribute('data-pinned-note'); }),
            notice: notices.textContent.trim(),
            toasts: Array.prototype.map.call(document.querySelectorAll('[data-toast-region] .toast'), function (item) {
                return item.querySelector('strong').textContent + (item.classList.contains('toast--undo') ? ' [Undo]' : '');
            }),
            posts: trace.filter(function (entry) { return entry.pin; }).map(function (entry) { return entry.pin; }),
            focus: (function (control) {
                if (control.closest('.toast--undo')) { return 'undo'; }
                return control.getAttribute('data-unpin-aside-note') ? 'card ' + control.getAttribute('data-unpin-aside-note')
                    : control.getAttribute('data-pin-note') ? 'row ' + control.getAttribute('data-pin-note') : control.tagName;
            })(document.activeElement)
        };
    }
    // A mouse press, as a click event says it (detail 1); activate() and press() read as the keyboard.
    function mouse(selector) { document.querySelector(selector).dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, detail: 1 })); }
    function posts() { return trace.filter(function (entry) { return entry.url && entry.url.indexOf('handler=GenerateReport') >= 0; }).length; }
    function reads() { return trace.filter(function (entry) { return entry.section === 'alert-check'; }).length; }
    function focused() {
        var control = document.activeElement;
        return control.id || (control.hasAttribute('data-alert-check-go') ? 'go-on' : control.className || control.tagName);
    }
    function readingLine() { return document.querySelector('[data-sticky-block]').getBoundingClientRect().bottom; }
    // The section link the reading line stands in, worked out apart from the script under test.
    function under() {
        var line = readingLine() + 16, key = null;
        Array.prototype.forEach.call(document.querySelectorAll('#case-main .record-section'), function (host) {
            if (key === null || host.getBoundingClientRect().top <= line) { key = host.getAttribute('data-section-parent') || host.getAttribute('data-section'); }
        });
        return key;
    }
    function at() {
        var line = readingLine();
        var current = document.querySelector('[data-section-link][aria-current="true"]');
        var marked = document.querySelector('.is-jump-target');
        var box = marked ? marked.getBoundingClientRect() : null;
        var tops = {};
        order.forEach(function (key) { tops[key] = Math.round(document.getElementById('section-' + key).getBoundingClientRect().top - line); });
        return {
            scrollY: Math.round(window.scrollY), max: document.documentElement.scrollHeight - window.innerHeight,
            current: current ? current.getAttribute('data-section-link') : null, under: under(), tops: tops,
            lazy: Array.prototype.map.call(document.querySelectorAll('[data-lazy]'), function (host) { return host.getAttribute('data-lazy'); }),
            loading: document.querySelectorAll('[data-lazy-state="loading"]').length,
            failed: Array.prototype.map.call(document.querySelectorAll('[data-lazy-state="failed"]'), function (host) { return host.getAttribute('data-lazy') + ': ' + host.textContent; }),
            fetched: trace.filter(function (entry) { return entry.section; }).map(function (entry) { return entry.section + (entry.lease ? '@' + entry.lease : ''); }),
            scrolls: trace.filter(function (entry) { return entry.type === 'scroll'; }).map(function (entry) { return entry.by; }),
            marked: marked ? marked.getAttribute('data-field') : null,
            markedCentre: box ? Math.round(box.top + box.height / 2) : null, middle: Math.round((line + window.innerHeight) / 2),
            markedInView: box ? box.top >= line && box.bottom <= window.innerHeight : null,
            version: document.querySelector('[data-case-record]').getAttribute('data-case-version'),
            saves: trace.filter(function (entry) { return entry.save; }).map(function (entry) { return (entry.wording ? 'with wording' : 'without wording') + (entry.refused ? ', refused' : ', landed'); }),
            wording: (wordingControl('nature') || {}).value, reference: state.reference,
            sent: trace.filter(function (entry) { return entry.save; }).map(function (entry) { return entry.blocks; }),
            status: (function (line) { return line && !line.hidden ? line.textContent.trim() : null; })(document.querySelector('[data-lease-line]'))
        };
    }
    </script><script src="/site.js"></script><script src="/workspace.js"></script><script>window.fixtureReady=true;</script></body></html>`;
}

const served = { '/workspace.js': workspaceScript, '/site.js': siteScript, '/site.css': siteStyles, '/workspace.css': workspaceStyles };
// A plain form post reaches this server, not the page's scripted fetch. Close case's is kept and
// answered as ClosureModel does with the e-mail tick: a redirect to the Case naming the message.
const plainPosts = [];
const server = createServer((req, res) => {
    if (req.method === 'POST' && req.url.startsWith('/closure')) {
        let body = '';
        req.on('data', chunk => { body += chunk; });
        req.on('end', () => {
            plainPosts.push(Object.fromEntries(new URLSearchParams(body)));
            res.writeHead(303, { Location: '/case?close=1&landed=1&open=abc&compose=reply&template=CaseRejection' });
            res.end();
        });
        return;
    }
    res.setHeader('Content-Type', req.url.endsWith('.js') ? 'text/javascript' : req.url.endsWith('.css') ? 'text/css' : 'text/html');
    res.end(served[req.url] || fixture());
});
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
const origin = `http://127.0.0.1:${server.address().port}`;
const proc = spawn(browser, ['--headless=new', '--disable-gpu', '--no-first-run', '--no-default-browser-check', '--no-sandbox',
    `--user-data-dir=${join(output, 'profile')}`, '--remote-debugging-port=0', 'about:blank'], { windowsHide: true, stdio: 'ignore' });
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
let ws, send;
const evidence = [], errors = [];
let failures = 0;
try {
    let port;
    for (let i = 0; i < 300 && !port; i++) {
        await delay(100);
        try { port = Number((await readFile(join(output, 'profile/DevToolsActivePort'), 'utf8')).split('\n')[0]); } catch { /* Starting. */ }
    }
    assert.ok(port, 'Browser starts');
    const target = (await (await fetch(`http://127.0.0.1:${port}/json`)).json()).find(t => t.type === 'page');
    ws = new WebSocket(target.webSocketDebuggerUrl);
    await new Promise(resolve => ws.onopen = resolve);
    let sequence = 0; const pending = new Map();
    ws.onmessage = event => {
        const message = JSON.parse(event.data);
        if (message.id) { pending.get(message.id)?.(message); pending.delete(message.id); }
        if (message.method === 'Runtime.exceptionThrown') { errors.push(message.params.exceptionDetails); }
    };
    send = (method, params = {}) => new Promise(resolve => {
        const id = ++sequence; pending.set(id, resolve); ws.send(JSON.stringify({ id, method, params }));
    });
    await send('Page.enable'); await send('Runtime.enable');
    await send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 800, deviceScaleFactor: 1, mobile: false });
    const evaluate = async expression => {
        const response = await send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true, userGesture: true });
        assert.ok(!response.result?.exceptionDetails, JSON.stringify(response.result?.exceptionDetails));
        return response.result?.result?.value;
    };
    const waitFor = async expression => {
        for (let i = 0; i < 200; i++) {
            if (await evaluate(expression)) { return; }
            await delay(25);
        }
        assert.fail('Browser condition did not become true: ' + expression);
    };
    let navigation = 0;
    const open = async (query = '') => {
        const marker = 'fixture=' + ++navigation;
        await send('Page.navigate', { url: origin + '/case?' + marker + (query ? '&' + query : '') });
        await waitFor(`location.search.indexOf('${marker}') >= 0 && window.fixtureReady === true`);
    };
    // The page at rest: where it stands unchanged across a quarter of a second (a smooth scroll has
    // ended, the scroll spy's own timer has run) and nothing loading beyond the answers a scenario holds.
    const settled = async (holding = 0) => {
        let last = null;
        for (let i = 0; i < 40; i++) {
            await delay(250);
            const now = JSON.stringify(await evaluate('(function () { var a = at(); return [a.scrollY, a.current, a.loading, a.lazy.length]; })()'));
            if (now === last && JSON.parse(now)[2] === holding) { return evaluate('at()'); }
            last = now;
        }
        assert.fail('The page did not come to rest.');
    };
    const mounted = key => waitFor(`!document.getElementById('section-${key}').hasAttribute('data-lazy')`);
    const sorted = list => [...list].sort();
    const landedOn = (state, key) => assert.ok(Math.abs(state.tops[key] - 8) <= 2,
        `${key} stands under the section row (it is ${state.tops[key]}px from it, 8 expected)`);
    // A scenario may note what it saw as it goes (seen), which the evidence keeps whether it passed or not.
    const scenario = async (name, run) => {
        const entry = { name }, seen = {};
        try { entry.value = await run(seen); entry.passed = true; console.log('PASS', name); }
        catch (error) {
            failures++; entry.passed = false; entry.error = error.message;
            try { entry.value = await evaluate('at()'); } catch { /* The page is gone. */ }
            console.log('FAIL', name, '\n     ', error.message.split('\n')[0]);
        }
        if (Object.keys(seen).length) { entry.seen = seen; }
        evidence.push(entry);
    };

    await scenario('Files from the top lands on Files, stays current, and the mark follows a drag afterwards (1496 T1, T2)', async () => {
        await open();
        await evaluate("press('[data-section-link=\"files\"]')");
        const landed = await settled();
        landedOn(landed, 'files');
        assert.equal(landed.current, 'files');
        assert.deepEqual(sorted(landed.fetched), ['files', 'notes', 'valuation', 'vehicle'], 'Notes is within reach of where Files lands');
        await evaluate('drag(3000)');
        const dragged = await settled();
        assert.equal(dragged.scrollY, 3000, 'The page stays where the drag left it');
        assert.equal(dragged.current, dragged.under);
        assert.notEqual(dragged.current, 'files');
        return { landed, dragged };
    });

    await scenario('A jump reads the sections before its target and none beyond its reach (1496 E1, T3)', async () => {
        await open();
        await evaluate("press('[data-section-link=\"estimate\"]')");
        const landed = await settled();
        landedOn(landed, 'estimate');
        assert.equal(landed.current, 'estimate');
        assert.deepEqual(sorted(landed.fetched), ['valuation', 'vehicle']);
        return landed;
    });

    await scenario('A field near the top of a section behind a slower earlier section (1496 D1, E1)', async () => {
        await open();
        await evaluate("holding.vehicle = true; press('#blocker-retail')");
        await mounted('valuation');
        await delay(800);
        await evaluate("release('vehicle')");
        const landed = await settled();
        assert.deepEqual(sorted(landed.fetched), ['valuation', 'vehicle'], 'Files and Notes are far below and are not read');
        landedOn(landed, 'valuation');
        assert.equal(landed.current, 'vehicle', "Valuation's link is Vehicle's");
        assert.equal(landed.marked, 'retail-trade');
        assert.equal(landed.markedInView, true);
        return landed;
    });

    await scenario('A field jump with nothing to wait for scrolls once and marks the section clicked (1496 E2)', async () => {
        await open();
        await evaluate("press('#blocker-claim')");
        const landed = await settled();
        assert.deepEqual(landed.scrolls, ['scrollTo']);
        landedOn(landed, 'claim');
        assert.equal(landed.current, 'claim');
        assert.equal(landed.marked, 'claim-number');
        assert.equal(landed.markedInView, true);
        assert.deepEqual(sorted(landed.fetched), ['valuation', 'vehicle'], 'Only what is within reach of Claim is read');
        return landed;
    });

    await scenario('A field deep in its section is centred beneath the section row', async () => {
        await open();
        await evaluate("press('#blocker-incident')");
        const landed = await settled();
        assert.deepEqual(landed.scrolls, ['scrollTo']);
        assert.ok(Math.abs(landed.markedCentre - landed.middle) <= 2, `The field's centre ${landed.markedCentre} is at the middle ${landed.middle}`);
        assert.equal(landed.current, 'claim');
        return landed;
    });

    await scenario('A document too short to land reads what follows and lands once it has grown (1496 clamp)', async () => {
        await open('short=files');
        await evaluate("holding.notes = true; press('[data-section-link=\"files\"]')");
        await mounted('files'); await mounted('vehicle'); await mounted('valuation');
        const clamped = await settled(1);
        assert.ok(clamped.scrollY >= clamped.max - 1, 'The page stands at its bottom');
        assert.ok(clamped.tops.files > 16, 'Files has not reached the section row yet');
        assert.equal(clamped.current, 'files');
        assert.equal(await evaluate('(held.notes || []).length'), 1, 'Notes is being read');
        await evaluate("release('notes')");
        const landed = await settled();
        landedOn(landed, 'files');
        assert.equal(landed.current, 'files');
        return { clamped, landed };
    });

    await scenario('?section= lands on its section (1496 S2)', async () => {
        await open('section=files');
        const landed = await settled();
        landedOn(landed, 'files');
        assert.equal(landed.current, 'files');
        return landed;
    });

    await scenario("Settlement's link to Valuation lands on Valuation under Vehicle's link (1496 S2)", async () => {
        await open();
        await evaluate("press('#to-valuation')");
        const landed = await settled();
        landedOn(landed, 'valuation');
        assert.equal(landed.current, 'vehicle');
        assert.deepEqual(sorted(landed.fetched), ['valuation', 'vehicle']);
        return landed;
    });

    await scenario('A commit that lands before the section is read does not lose the jump (1497 D2)', async () => {
        await open('editing=1');
        await evaluate("holding.save = true; holding.files = true; edit('CL-2'); press('[data-section-link=\"files\"]')");
        await waitFor('(held.save || []).length === 1 && (held.files || []).length === 1');
        await evaluate("release('save')");
        await waitFor("at().version === '2'");
        await delay(400);
        await evaluate("release('files')");
        const landed = await settled();
        assert.deepEqual(landed.lazy.indexOf('files'), -1, 'Files is drawn');
        landedOn(landed, 'files');
        assert.equal(landed.current, 'files');
        assert.equal(landed.current, landed.under, 'The mark and the page agree');
        assert.deepEqual(landed.fetched.filter(entry => entry.startsWith('files')), ['files@lease-1', 'files@lease-2'],
            'Files is read again with the lease the commit left');
        await evaluate('drag(2000)');
        const dragged = await settled();
        assert.equal(dragged.scrollY, 2000, 'Nothing scrolls the page back');
        assert.equal(dragged.current, dragged.under);
        return { landed, dragged };
    });

    await scenario('A resize does not lose a jump still waiting, and lets go a link held at the bottom (1497 T4)', async () => {
        await open();
        await evaluate("holding.files = true; press('[data-section-link=\"files\"]')");
        await mounted('vehicle'); await mounted('valuation');
        await evaluate("window.dispatchEvent(new Event('resize'))");
        await delay(200);
        const waiting = await evaluate('at()');
        assert.equal(waiting.current, 'files', 'The clicked link is held while its section is read');
        await evaluate("release('files')");
        const landed = await settled();
        landedOn(landed, 'files');
        assert.equal(landed.current, 'files');
        // Notes is the last section and short, so the page stands at its bottom with Files under the row.
        await open('short=notes');
        await evaluate("press('[data-section-link=\"notes\"]')");
        const bottom = await settled();
        assert.equal(bottom.current, 'notes', 'The clicked link is held at the bottom of the page');
        assert.notEqual(bottom.under, 'notes');
        await evaluate('drag(at().scrollY - 200)');
        await evaluate("window.dispatchEvent(new Event('resize'))");
        await delay(200);
        const released = await evaluate('at()');
        assert.equal(released.current, released.under);
        return { waiting, landed, bottom, released };
    });

    await scenario('A section that cannot be read ends the jump to it (1497 T4)', async () => {
        await open();
        await evaluate("failing.files = true; press('[data-section-link=\"files\"]')");
        const after = await settled();
        assert.deepEqual(after.failed, ['files: This section could not be loaded.']);
        assert.equal(after.current, after.under);
        return after;
    });

    await scenario('An earlier section that cannot be read does not hold the jump (1497 T4)', async () => {
        await open();
        await evaluate("failing.vehicle = true; press('[data-section-link=\"estimate\"]')");
        const landed = await settled();
        assert.deepEqual(landed.failed, ['vehicle: This section could not be loaded.']);
        landedOn(landed, 'estimate');
        assert.equal(landed.current, 'estimate');
        return landed;
    });

    await scenario('Wording the Case refused is left out of the saves that follow, and stays on screen (1814)', async () => {
        const saved = count => waitFor(`trace.filter(function (entry) { return entry.save; }).length === ${count} && (held.save || []).length === 0`);
        await open('editing=1');
        await evaluate("reportReady = false; type('My own words.')");
        await saved(1); await delay(600);
        const refused = await evaluate('at()');
        assert.deepEqual(refused.saves, ['with wording, refused']);
        assert.equal(refused.status, wordingRefusal, 'The ribbon says why in the sentence its owner holds');
        assert.equal(refused.wording, 'My own words.');
        await evaluate("edit('CL-2')");
        await saved(2); await delay(600);
        const landed = await evaluate('at()');
        assert.deepEqual(landed.saves, ['with wording, refused', 'without wording, landed'], 'The save that follows leaves the refused wording out');
        assert.equal(landed.version, '2');
        assert.equal(landed.reference, 'CL-2');
        assert.equal(landed.wording, 'My own words.', 'The typed wording is still on the page after the catch up');
        await evaluate("type('My own words, changed.')");
        await saved(3); await delay(600);
        const again = await evaluate('at()');
        assert.equal(again.saves[2], 'with wording, refused', 'Wording changed further is offered again');
        await evaluate("reportReady = true; type('My final words.')");
        await saved(4); await delay(600);
        const stored = await evaluate('at()');
        assert.equal(stored.saves[3], 'with wording, landed');
        assert.equal(stored.wording, 'My final words.');
        return { refused, landed, again, stored };
    });

    await scenario('Refused wording is offered again by the page once the report is ready, and once only (2043)', async () => {
        const saved = count => waitFor(`trace.filter(function (entry) { return entry.save; }).length === ${count}`);
        await open('editing=1');
        await evaluate("reportReady = false; type('My own words.')");
        await saved(1); await delay(600);
        // The save that makes the report ready: the catch up after it draws the wording blocks again.
        await evaluate("reportReady = true; edit('CL-2')");
        await saved(3); await delay(800);
        const stored = await evaluate('at()');
        assert.deepEqual(stored.saves, ['with wording, refused', 'without wording, landed', 'with wording, landed']);
        assert.deepEqual(stored.sent[2], { natureTitle: '', natureText: 'My own words.', settlementTitle: '', settlementText: '' },
            'It carries what the Engineer wrote and nothing the page merely still showed');
        assert.equal(stored.wording, 'My own words.');
        assert.match(stored.status, /^Saved/);
        // A page that draws the blocks while the Save still refuses: offered once, then left to the Engineer.
        await open('editing=1');
        await evaluate("reportReady = false; pageDrawsBlocks = true; type('My own words.')");
        await saved(2); await delay(1500);
        const waiting = await evaluate('at()');
        assert.deepEqual(waiting.saves, ['with wording, refused', 'with wording, refused'], 'Refused again, it is not offered a third time');
        assert.equal(waiting.wording, 'My own words.');
        return { stored, waiting };
    });

    await scenario('A block left as the page drew it is sent as no change; what the Engineer wrote is sent (2042)', async () => {
        const saved = count => waitFor(`trace.filter(function (entry) { return entry.save; }).length === ${count}`);
        await open('editing=1');
        await evaluate("type('My own words.')");
        await saved(1); await delay(600);
        let sent = (await evaluate('at()')).sent;
        assert.deepEqual(sent[0], { natureTitle: '', natureText: 'My own words.', settlementTitle: '', settlementText: '' },
            'The untouched heading and the untouched block travel blank; the page still shows them');
        assert.equal(await evaluate("wordingControl('settlement').value"), 'Composed settlement.');
        await evaluate("type('Outcome', 'settlement', 'title')");
        await saved(2); await delay(600);
        sent = (await evaluate('at()')).sent;
        assert.deepEqual(sent[1], { natureTitle: '', natureText: 'My own words.', settlementTitle: 'Outcome', settlementText: '' });
        await evaluate("type('Composed.')");
        await saved(3); await delay(600);
        sent = (await evaluate('at()')).sent;
        assert.equal(sent[2].natureText, '', 'Wording put back to the composed sentence is no change again');
        return sent;
    });

    // Issue 2110: what the redraw after a save keeps. Each scenario notes what it saw and asserts at the
    // end, so a run against the scripts before the fix records every part of it.
    const stored = "state.lines.map(function (line) { return line.text; })";
    const removeWing = "press('[data-estimate-grid-body] tr[data-estimate-line]:nth-child(2) button[name=\"removeLine\"]')";

    await scenario('A Mileage source pick made while a save is in flight is sent as a pick (PR 2461)', async () => {
        const mileageSent = "saved().map(function (entry) { return entry.mileage; })";
        // A second pick while the first is saving.
        await open('editing=1');
        await evaluate("holding.save = true; holding.page = true; pick('c-a')");
        await waitFor('(held.save || []).length === 1');
        await evaluate("pick('c-b'); release('save')");
        await waitFor('saved().length === 2'); await delay(600);
        const second = await evaluate(mileageSent);
        assert.deepEqual(second[0], { typed: 'false', source: 'c-a', value: '50921', unit: 'miles' });
        assert.deepEqual(second[1], { typed: 'false', source: 'c-b', value: '80467', unit: 'kilometres' },
            'The second save carries the second pick, its figure and unit');
        const cell = await evaluate("(function (c) { return { opened: c.getAttribute('data-mileage-opened'), word: c.getAttribute('data-source-word'), opened2: document.querySelector('[name=\"mileageOpened\"]').value, unit2: document.querySelector('[name=\"mileageUnitOpened\"]').value }; })(document.querySelector('[data-mileage-source]'))");
        assert.deepEqual(cell, { opened: '80467', word: 'Extracted', opened2: '80467', unit2: 'kilometres' },
            'Once the second save lands, the cell and the opened pair describe what was saved');
        // A pick while an unrelated save is in flight.
        await open('editing=1');
        await evaluate("holding.save = true; holding.page = true; edit('CL-2')");
        await waitFor('(held.save || []).length === 1');
        await evaluate("pick('c-a'); release('save')");
        await waitFor('saved().length === 2'); await delay(600);
        const unrelated = await evaluate(mileageSent);
        assert.deepEqual(unrelated[0], { typed: 'false', source: 'c-lookup', value: '49089', unit: 'miles' });
        assert.deepEqual(unrelated[1], { typed: 'false', source: 'c-a', value: '50921', unit: 'miles' },
            'The pick made during another save is sent with its figure');
        return { second, unrelated };
    });

    await scenario('Undo puts back an Estimate line, or every line, whose removal has saved (2110 item 1)', async seen => {
        // The removal saved and the catch up drew the Repair Spec afresh.
        await open('editing=1');
        await evaluate(`mark('#section-estimate'); ${removeWing}`);
        await waitFor("saved().length === 1 && drawn('#section-estimate')");
        seen.removed = await evaluate(stored);
        await evaluate("press('.toast--undo button')");
        await delay(2500);
        seen.afterRedraw = await evaluate(`({ page: lines(), stored: ${stored}, saves: at().saves })`);
        // The removal saved, and the catch up is still on its way: the rows on the page took new ids.
        await open('editing=1');
        await evaluate(`holding.page = true; ${removeWing}`);
        await waitFor("saved().length === 1 && (held.page || []).length === 1");
        await evaluate("press('.toast--undo button')");
        await delay(300);
        await evaluate("release('page')");
        await delay(2500);
        seen.beforeRedraw = await evaluate(`({ page: lines(), stored: ${stored}, saves: at().saves })`);
        // Undo pressed while the removal's own save is still in flight: answered ids land on posted rows, restored row clears its retired id.
        await open('editing=1');
        await evaluate(`holding.save = true; ${removeWing}`);
        await waitFor('(held.save || []).length === 1');
        await evaluate("press('.toast--undo button'); release('save')");
        await delay(2500);
        seen.duringSave = await evaluate(`({ page: lines(), stored: ${stored}, saves: at().saves })`);
        // Undo then Done pressed while the removal's own save is still in flight: Done waits for the restore save.
        await open('editing=1');
        await evaluate(`holding.save = true; ${removeWing}`);
        await waitFor('(held.save || []).length === 1');
        await evaluate("press('.toast--undo button'); press('[data-case-done]'); release('save')");
        await delay(2500);
        seen.duringSaveDone = await evaluate(`({ stored: ${stored}, saves: at().saves, editing: document.querySelector('[data-case-record]').getAttribute('data-case-editing') })`);
        // Edit Bumper, remove Wing, press Undo while Bumper's save is still in flight: each row keeps its own id.
        await open('editing=1');
        await evaluate("holding.save = true; var box = document.querySelector('[data-estimate-grid-body] tr[data-estimate-line]:nth-child(1) input[name=\"lineDescription\"]'); box.value = 'Bumper 2'; box.dispatchEvent(new Event('input', { bubbles: true }))");
        await waitFor('(held.save || []).length === 1');
        await evaluate(`${removeWing}; press('.toast--undo button'); release('save')`);
        await delay(2500);
        seen.duringEarlierSave = await evaluate(`({ page: lines(), stored: ${stored}, saves: at().saves, firstWritten: saved()[0].writtenLines, secondPosted: saved()[1].postedLines })`);
        // Delete all, press Undo while Delete all's save is still in flight: empty answer retires old ids and restore save lands.
        await open('editing=1');
        await evaluate("holding.save = true; press('[data-estimate-delete-all]')");
        await waitFor("!document.getElementById('delete-lines-dialog').hidden");
        await evaluate("press('[data-delete-lines-confirm]')");
        await waitFor('(held.save || []).length === 1');
        await evaluate("press('.toast--undo button'); release('save')");
        await delay(2500);
        seen.duringDeleteAllSave = await evaluate(`({ page: lines(), stored: ${stored}, saves: at().saves })`);
        // Refused removal save, Undo pressed before the catch up draws the Case's lines again: it keeps the
        // line's original id so the next save preserves provenance.
        await open('editing=1');
        await evaluate(`holding.page = true; window.refuseNextSave = true; ${removeWing}`);
        await waitFor("saved().length === 1 && (held.page || []).length === 1");
        await evaluate("press('.toast--undo button')");
        await delay(300);
        await evaluate("release('page')");
        await delay(2500);
        seen.refusedRemoval = await evaluate(`({ saves: at().saves, secondPosted: saved()[1].postedLines })`);
        // Refused removal save, then the catch up draws the Case's lines again: Undo puts nothing back a second time.
        await open('editing=1');
        await evaluate(`mark('#section-estimate'); window.refuseNextSave = true; ${removeWing}`);
        await waitFor("saved().length === 1 && drawn('#section-estimate')");
        await evaluate("press('.toast--undo button')");
        await delay(2500);
        seen.refusedRedrawn = await evaluate(`({ page: lines(), stored: ${stored}, saves: at().saves })`);
        // Delete all saved and drawn afresh.
        await open('editing=1');
        await evaluate("mark('#section-estimate'); press('[data-estimate-delete-all]')");
        await waitFor("!document.getElementById('delete-lines-dialog').hidden");
        await evaluate("press('[data-delete-lines-confirm]')");
        await waitFor("saved().length === 1 && drawn('#section-estimate')");
        seen.deleted = await evaluate(stored);
        await evaluate("press('.toast--undo button')");
        await delay(2500);
        seen.afterDeleteAll = await evaluate(`({ page: lines(), stored: ${stored}, saves: at().saves })`);

        const every = ['Bumper', 'Wing', 'Door'], twice = ['without wording, landed', 'without wording, landed'];
        assert.deepEqual(seen.removed, ['Bumper', 'Door']);
        assert.deepEqual(seen.afterRedraw.page, every, 'The line is back in its place in the Repair Spec on the page');
        assert.deepEqual(seen.afterRedraw.saves, twice, 'Putting it back is saved');
        assert.deepEqual(seen.afterRedraw.stored, every);
        assert.deepEqual(seen.beforeRedraw.saves, twice, 'The line put back after its removal saved is not refused as a line the Case no longer has');
        assert.deepEqual(seen.beforeRedraw.stored, every);
        assert.deepEqual(seen.beforeRedraw.page, every);
        assert.deepEqual(seen.duringSave.saves, twice, 'Undo pressed while the removal save is in flight clears retired id and the following save lands');
        assert.deepEqual(seen.duringSave.stored, every);
        assert.deepEqual(seen.duringSave.page, every);
        assert.deepEqual(seen.duringSaveDone.saves, twice, 'Undo then Done while removal save is in flight saves the restored line before Done finishes');
        assert.deepEqual(seen.duringSaveDone.stored, every);
        assert.equal(seen.duringSaveDone.editing, 'false');
        assert.deepEqual(seen.duringEarlierSave.saves, twice, 'Undo while an earlier save is in flight keeps each row on its own id');
        assert.deepEqual(seen.duringEarlierSave.stored, ['Bumper 2', 'Wing', 'Door']);
        assert.deepEqual(seen.duringEarlierSave.page, ['Bumper 2', 'Wing', 'Door']);
        assert.deepEqual(seen.duringEarlierSave.secondPosted, seen.duringEarlierSave.firstWritten, 'Second save posts Wing and Door with their own ids from the first save');
        assert.deepEqual(seen.duringDeleteAllSave.saves, twice, 'Undo while Delete all save is in flight clears retired ids on empty carrier and restore save lands');
        assert.deepEqual(seen.duringDeleteAllSave.stored, every);
        assert.deepEqual(seen.duringDeleteAllSave.page, every);
        assert.deepEqual(seen.refusedRemoval.saves, ['without wording, refused', 'without wording, landed']);
        assert.equal(seen.refusedRemoval.secondPosted[1].id, 'L2', 'Undo after a refused removal keeps the line id');
        assert.deepEqual(seen.refusedRedrawn.page, every, 'After a refused removal and its redraw each line is on the page once, Undo or not');
        assert.deepEqual(seen.refusedRedrawn.stored, every);
        assert.deepEqual(seen.refusedRedrawn.saves, ['without wording, refused'], 'Undo after the redraw saves nothing');
        assert.deepEqual(seen.deleted, []);
        assert.deepEqual(seen.afterDeleteAll.page, every, 'Every line is back after Delete all saved');
        assert.deepEqual(seen.afterDeleteAll.saves, twice);
        assert.deepEqual(seen.afterDeleteAll.stored, every);
        return seen;
    });

    // Three images stand in the report at places 1, 2 and 3 (occ1, occ2, occ3), each at preparation version 1.
    // A move of occ1 renumbers the others as the page's grid does, so one move posts every tile it displaced.
    const imageStanding = `({ posts: saved().map(function (entry) { return entry.edits; }),
        server: ['occ1', 'occ2', 'occ3'].map(function (id) { var image = state.images[id]; return id + ':' + image.order + '@' + image.version + (image.rotation ? 'r' + image.rotation : ''); }).join(','),
        boxes: ['occ1', 'occ2', 'occ3'].map(function (id) { return document.getElementById('image-order-' + id).value; }).join(','),
        hidden: document.querySelectorAll('[data-preparation-hidden]').length })`;
    const moveImage = value => `(function () { var box = document.getElementById('image-order-occ1'); box.value = '${value}'; box.dispatchEvent(new Event('change', { bubbles: true })); })()`;

    await scenario('Removing three report images keeps the neighbouring tiles and reading position (2598)', async seen => {
        await open('editing=1&section=files&images=many');
        await evaluate("drag(document.querySelector('[data-image-grid]').getBoundingClientRect().top + window.scrollY - 125)");
        await settled();
        seen.before = await evaluate(`({ y: window.scrollY, neighbour: document.querySelector('[data-image-tile="occ8"]').getBoundingClientRect().top })`);
        seen.removals = [];
        for (const id of ['occ1', 'occ2', 'occ3']) {
            await evaluate("holding.page = true; activate('#report-" + id + "')");
            await waitFor("(held.page || []).length === 1");
            const response = await evaluate(`({ y: window.scrollY, neighbour: document.querySelector('[data-image-tile="occ8"]').getBoundingClientRect().top,
                focus: document.activeElement.id, first: document.querySelector('[data-image-grid] [data-image-tile]').getAttribute('data-image-tile'),
                membership: document.querySelector('#report-${id}').getAttribute('aria-pressed'),
                count: Number(document.querySelector('[data-image-report-count]').textContent),
                posted: trace.filter(function (item) { return item.report; }).map(function (item) { return item.report; }) })`);
            assert.equal(response.membership, 'false');
            assert.equal(response.count, 23 - seen.removals.length);
            assert.equal(response.focus, 'report-' + id, 'Focus remains on the acted-on tile without moving the viewport');
            assert.equal(response.posted.length, seen.removals.length + 1);
            assert.equal(response.posted.at(-1).method, 'POST');
            assert.equal(response.posted.at(-1).id, id);
            assert.equal(response.posted.at(-1).inReport, 'false');
            assert.equal(response.posted.at(-1).lease, 'lease-' + (seen.removals.length + 1));
            assert.equal(response.posted.at(-1).version, String(seen.removals.length + 1));
            assert.ok(response.posted.at(-1).operationKey);
            assert.equal(response.posted.at(-1).view, 'inspection');
            assert.equal(response.first, 'occ' + (seen.removals.length + 2));
            assert.ok(Math.abs(response.y - seen.before.y) <= 2, 'The response keeps the viewport position');
            assert.ok(response.neighbour >= 96 && response.neighbour < 800, 'A neighbouring image remains visible');
            await evaluate("release('page')");
            await settled();
            const after = await evaluate('window.scrollY');
            assert.ok(Math.abs(after - seen.before.y) <= 2, 'Catch-up keeps the viewport position');
            seen.removals.push({ response, after });
        }
        return seen;
    });

    await scenario('An image reply leaves the viewer or a control reached during the request in focus (2598)', async seen => {
        await open('editing=1&section=files&images=many');
        await evaluate("press('[data-image-tile=\"occ1\"] [data-evidence-item]'); activate('#viewer-report')");
        await waitFor("trace.some(function (item) { return item.report && item.report.id === 'occ1'; })");
        await waitFor("document.querySelector('#report-occ1').getAttribute('aria-pressed') === 'false'");
        await settled();
        seen.viewer = await evaluate("({ focus: document.activeElement.id, open: !document.querySelector('[data-case-viewer]').hidden, posted: trace.filter(function (item) { return item.report; }).length })");
        assert.equal(seen.viewer.focus, 'viewer-report');
        assert.equal(seen.viewer.open, true);
        assert.equal(seen.viewer.posted, 1);

        await open('editing=1&section=files&images=many');
        await evaluate("drag(document.querySelector('[data-image-grid]').getBoundingClientRect().top + window.scrollY - 125); holding['in-report'] = true; activate('#report-occ1')");
        await waitFor("(held['in-report'] || []).length === 1");
        await evaluate("document.getElementById('reference').focus({ preventScroll: true }); drag(window.scrollY + 100); window.positionWhileWaiting = window.scrollY; release('in-report')");
        await waitFor("document.querySelector('#report-occ1').getAttribute('aria-pressed') === 'false'");
        await settled();
        seen.moved = await evaluate("({ focus: document.activeElement.id, y: window.scrollY, expected: window.positionWhileWaiting })");
        assert.equal(seen.moved.focus, 'reference', 'The reply does not take focus from another live control');
        assert.ok(Math.abs(seen.moved.y - seen.moved.expected) <= 2, 'The reply keeps the position reached while waiting');
        return seen;
    });

    await scenario('A newer image order survives the answer to an earlier one, and each post carries the version returned (2543)', async seen => {
        await open('editing=1&section=files&images=report');
        await evaluate("holding.save = true");
        // Move 1: occ1 to place 2 puts occ2 at 1, so the first save posts occ1 2@1 and occ2 1@1.
        await evaluate(moveImage(2));
        await waitFor('(held.save || []).length === 1');
        // Move 2, while that save is in flight: occ1 to place 3 puts occ3 at 2 (occ2 stays at 1).
        await evaluate(moveImage(3));
        await evaluate("release('save')");
        // The first answer returns occ1 and occ2 at version 2. occ1's place 3 is newer than the answer's 2, so it
        // stays; occ2 is acknowledged; occ3 (never posted) is at version 1. Save 2 posts occ1 3@2 and occ3 2@1.
        await waitFor('saved().length === 2');
        await delay(1500);
        seen.whileInFlight = await evaluate(imageStanding);
        // Move 3, after both saves landed: occ1 (now at version 3) to place 1 shifts occ2 to 2 (version 2)
        // and occ3 to 3 (version 2): occ1 1@3, occ2 2@2, occ3 3@2.
        await evaluate(moveImage(1));
        await waitFor('saved().length === 3');
        await delay(1500);
        seen.afterLanded = await evaluate(imageStanding);

        assert.deepEqual(seen.whileInFlight.posts, ['occ1:2@1,occ2:1@1', 'occ1:3@2,occ3:2@1'], 'The second move posts its own places on the versions the first save returned, and posts nothing already acknowledged');
        assert.equal(seen.whileInFlight.boxes, '3,1,2', 'Adopting the first answer does not put the earlier place back on the page');
        assert.equal(seen.whileInFlight.server, 'occ1:3@3,occ2:1@2,occ3:2@2');
        assert.equal(seen.whileInFlight.hidden, 0, 'Nothing is left staged once the last move has landed');
        assert.deepEqual(seen.afterLanded.posts, ['occ1:2@1,occ2:1@1', 'occ1:3@2,occ3:2@1', 'occ1:1@3,occ2:2@2,occ3:3@2']);
        assert.equal(seen.afterLanded.boxes, '1,2,3');
        assert.equal(seen.afterLanded.server, 'occ1:1@4,occ2:2@3,occ3:3@3');
        return seen;
    });

    await scenario('A move made while a tag answer is held keeps its places when the answer returns the older ones (2543)', async seen => {
        const moveOf = (id, value) => `(function () { var box = document.getElementById('image-order-${id}'); box.value = '${value}'; box.dispatchEvent(new Event('change', { bubbles: true })); })()`;
        // Move 1 lands: occ1 to place 2 posts occ1 2@1 and occ2 1@1, leaving occ2 1@2, occ1 2@2, occ3 3@1.
        await open('editing=1&section=files&images=report');
        await evaluate(moveImage(2));
        await waitFor('saved().length === 1');
        await delay(1500);
        // A tag on occ1 is held; its answer returns those same places and versions (no preparation version moves).
        await evaluate("tagPlaces = { occ2: 1, occ1: 2, occ3: 3 }; holding.tag = true; press('#tag-image-occ1')");
        await waitFor('(held.tag || []).length === 1');
        // While it is held occ3 moves to place 1, which displaces occ2 to 2 and occ1 to 3.
        await evaluate(moveOf('occ3', 1));
        await evaluate("release('tag')");
        // The answer redraws the grid with no snapshot; every moved place stays, on the versions the answer holds.
        // The one save posts occ1 3@2, occ2 2@2 and occ3 1@1, and the Case then holds occ1 3@3, occ2 2@3, occ3 1@2.
        await waitFor('saved().length === 2');
        await delay(1500);
        seen.held = await evaluate(imageStanding);

        assert.deepEqual(seen.held.posts, ['occ1:2@1,occ2:1@1', 'occ1:3@2,occ2:2@2,occ3:1@1'], 'The move posts its places once, on the versions the tag answered');
        assert.equal(seen.held.boxes, '3,2,1', 'The tag answer does not put its older places over the newer move');
        assert.equal(seen.held.server, 'occ1:3@3,occ2:2@3,occ3:1@2');
        assert.equal(seen.held.hidden, 0, 'Nothing is left staged');
        return seen;
    });

    await scenario('A tag answer leaves a neighbour its server place and a newer move its own, and a removal clears the place (2543)', async seen => {
        // After move 1 lands (occ1 2@1, occ2 1@1 posted; both now version 2, occ3 version 1) an Overview tag on
        // occ1 prints occ1 at 1 and occ2 at 2 with no preparation version moving. While that answer is held,
        // occ2 is turned: its turn is staged with no place of its own, so the answer's place 2 is its place and
        // the save posts occ2 2@2 with the turn (r90), occ1 and occ3 being unchanged.
        await open('editing=1&section=files&images=report');
        await evaluate(moveImage(2));
        await waitFor('saved().length === 1');
        await delay(1500);
        await evaluate("tagPlaces = { occ1: 1, occ2: 2, occ3: 3 }; holding.tag = true; press('#tag-image-occ1')");
        await waitFor('(held.tag || []).length === 1');
        await evaluate("press('[data-image-tile=\"occ2\"] [data-preparation-rotate]')");
        await evaluate("release('tag')");
        await waitFor('saved().length === 2');
        await delay(1500);
        seen.neighbour = await evaluate(imageStanding);
        // A Third party tag on occ3 takes it out of the report: its version advances (1 to 2), it holds no
        // place, and nothing more is posted.
        await open('editing=1&section=files&images=report');
        await evaluate(moveImage(2));
        await waitFor('saved().length === 1');
        await delay(1500);
        await evaluate("tagRemoves = 'occ3'; press('#tag-image-occ3')");
        await delay(2000);
        seen.removed = await evaluate(imageStanding + ".boxes");
        seen.removedImage = await evaluate("({ posts: saved().length, server: state.images.occ3.version + ':' + state.images.occ3.order, disabled: document.getElementById('image-order-occ3').disabled })");

        assert.deepEqual(seen.neighbour.posts, ['occ1:2@1,occ2:1@1', 'occ2:2@2r90'], 'The turned neighbour posts the place the tag answered, on the version it holds');
        assert.equal(seen.neighbour.boxes, '1,2,3', 'The tag answer prints its places');
        assert.equal(seen.neighbour.server, 'occ1:1@2,occ2:2@3r90,occ3:3@1');
        assert.equal(seen.neighbour.hidden, 0);
        assert.equal(seen.removed, '2,1,', 'An image out of the report holds no place');
        assert.equal(seen.removedImage.posts, 1, 'Taking the image out of the report posts nothing more');
        assert.equal(seen.removedImage.server, '2:null');
        assert.equal(seen.removedImage.disabled, true);
        return seen;
    });

    await scenario('A rotation staged across a commit is saved, and Files drawn afresh keeps the open tag picker and its name (2110 item 2)', async seen => {
        const rotations = "({ stored: state.prep.rotation, sent: saved().map(function (entry) { return entry.rotation === undefined ? null : entry.rotation; }), saves: at().saves })";
        // Staged while a commit that carried no rotation is in flight.
        await open('editing=1&section=files');
        await evaluate("holding.save = true; edit('CL-2')");
        await waitFor('(held.save || []).length === 1');
        await evaluate("press('[data-preparation-rotate]'); release('save')");
        await delay(2500);
        seen.besideOther = await evaluate(rotations);
        // Turned again while the commit carrying the first turn is in flight.
        await open('editing=1&section=files');
        await evaluate("holding.save = true; press('[data-preparation-rotate]')");
        await waitFor('(held.save || []).length === 1');
        await evaluate("press('[data-preparation-rotate]'); release('save')");
        await delay(2500);
        seen.turnedAgain = await evaluate(rotations);
        // The tag picker open, a new tag's name typed in it, as the commit carrying a rotation lands.
        await open('editing=1&section=files');
        await evaluate("holding.save = true; press('[data-preparation-rotate]')");
        await waitFor('(held.save || []).length === 1');
        await evaluate("mark('#section-files'); document.querySelector('[data-tag-picker]').open = true;"
            + " var box = document.getElementById('tag-name-occ1'); box.focus(); box.value = 'Rear'; box.dispatchEvent(new Event('input', { bubbles: true })); box.setSelectionRange(2, 2)");
        await evaluate("release('save')");
        await waitFor("drawn('#section-files')");
        await delay(800);
        seen.picker = await evaluate("({ open: document.querySelector('[data-tag-picker]').open, name: document.getElementById('tag-name-occ1').value,"
            + " focused: document.activeElement.id, caret: document.activeElement.selectionStart, stored: state.prep.rotation })");

        assert.equal(seen.besideOther.stored, 90, 'The turn staged while another commit was in flight is saved');
        assert.deepEqual(seen.besideOther.saves, ['without wording, landed', 'without wording, landed']);
        assert.equal(seen.turnedAgain.stored, 180, 'The second turn, staged while the first was in flight, is saved');
        assert.deepEqual(seen.turnedAgain.sent, [90, 180]);
        assert.deepEqual(seen.turnedAgain.saves, ['without wording, landed', 'without wording, landed']);
        assert.equal(seen.picker.stored, 90);
        assert.equal(seen.picker.open, true, 'The tag picker stands open in the Files drawn afresh');
        assert.equal(seen.picker.name, 'Rear', 'The name typed in it stays');
        assert.equal(seen.picker.focused, 'tag-name-occ1', 'The cursor stays in it');
        assert.equal(seen.picker.caret, 2);
        return seen;
    });

    await scenario('A wording block moved and then clicked into keeps the cursor after the redraw (2110 item 3)', async seen => {
        await open('editing=1');
        await evaluate("mark('#section-report'); press('[data-wording-block=\"settlement\"] [data-wording-up]');"
            + " var text = wordingControl('settlement'); text.focus(); text.setSelectionRange(4, 4)");
        await waitFor("saved().length === 1 && drawn('#section-report')");
        await delay(300);
        Object.assign(seen, await evaluate("(function () { var row = document.activeElement.closest('[data-wording-block]'); return {"
            + " drawn: Array.prototype.map.call(document.querySelectorAll('[data-wording-block]'), function (block) { return block.getAttribute('data-wording-block'); }),"
            + " stored: state.order.slice(), block: row ? row.getAttribute('data-wording-block') : null, id: document.activeElement.id,"
            + " wording: document.activeElement.hasAttribute('data-wording-text'), caret: document.activeElement.selectionStart }; })()"));
        assert.deepEqual(seen.stored, ['settlement', 'nature']);
        assert.deepEqual(seen.drawn, ['settlement', 'nature'], 'The Report is drawn in the order the move saved');
        assert.equal(seen.block, 'settlement', 'The cursor is in the block the Engineer clicked into');
        assert.equal(seen.wording, true);
        assert.equal(seen.caret, 4);
        return seen;
    });

    await scenario("Text typed into the second Other row returns to the second Other row after the redraw (2110 item 3)", async seen => {
        await open('editing=1');
        await evaluate("mark('#section-valuation'); press('#f-valuation-add-1');"
            + " var box = document.querySelector('[data-valuation-add=\"1\"] input[type=\"text\"]'); box.value = 'Tow bar'; box.dispatchEvent(new Event('input', { bubbles: true }))");
        await waitFor("saved().length === 1 && drawn('#section-valuation')");
        await delay(300);
        seen.rows = await evaluate("Array.prototype.map.call(document.querySelectorAll('[data-valuation-other]'), function (row) {"
            + " return { ticked: row.querySelector('[data-preset-toggle]').checked, name: row.querySelector('input[type=\"text\"]').value }; })");
        seen.stored = await evaluate('state.others.length');
        assert.equal(seen.stored, 0, 'A row short of its amount is recorded nowhere');
        assert.deepEqual(seen.rows, [{ ticked: false, name: '' }, { ticked: true, name: 'Tow bar' }], 'Other 1 stays blank and Other 2 holds what was typed in it');
        return seen;
    });

    await scenario("A guide card's notices stand across a save's redraw until the card is acted on again or the Case supersedes them (2110 item 4)", async seen => {
        const card = '[data-valuation-entry="cazana"]';
        const says = "({ notice: (function (n) { return n.hidden ? null : (n.querySelector('[data-valuation-refused]').hidden ? '' : n.querySelector('[data-valuation-refused]').textContent); })(document.querySelector('" + card + " [data-valuation-notice]')),"
            + " needs: !document.querySelector('" + card + " [data-valuation-needs-retail]').hidden,"
            + " preview: (function (e) { return e ? e.textContent.trim() : null; })(document.querySelector('[data-valuation-preview-host] [data-valuation-error]')) })";
        const redrawnAfter = async (action, count) => {
            await evaluate(`mark('#section-valuation'); ${action}`);
            await waitFor(`saved().length === ${count} && drawn('#section-valuation') && !document.querySelector('[data-valuation-get][data-busy]')`);
            await delay(400);
            return evaluate(says);
        };
        // Cazana cannot value the vehicle, and a click on its card with no retail: both stand across an
        // unrelated save, and go once system work fills the card.
        await open('editing=1');
        await evaluate(`press('#get-cazana')`);
        await waitFor("!document.querySelector('[data-valuation-get][data-busy]')");
        await evaluate(`press('${card}')`);
        seen.shown = await evaluate(says);
        seen.unrelated = await redrawnAfter("edit('CL-2')", 1);
        seen.filled = await redrawnAfter("state.cazana = { retail: '9500', trade: '8500' }; edit('CL-3')", 2);
        // Get valuation pressed again: the notice goes, and the card's figures keep it gone.
        await open('editing=1');
        await evaluate(`press('#get-cazana')`);
        await waitFor("!document.querySelector('[data-valuation-get][data-busy]')");
        await evaluate(`getAnswer = 'ok'; press('#get-cazana')`);
        await waitFor("saved().length === 1 && !document.querySelector('[data-valuation-get][data-busy]')");
        await delay(600);
        seen.actedOn = await evaluate(says);
        // Core refuses the calculation and the Save records none: the refusal stands across the save that
        // carried the change and an unrelated one; worked out at last, it goes.
        await open('editing=1');
        seen.refused = await redrawnAfter("calculable = false; press('#f-valuation-add-0'); var row = document.querySelector('[data-valuation-add=\"0\"]');"
            + " var label = row.querySelector('input[type=\"text\"]'); label.value = 'Tow bar'; label.dispatchEvent(new Event('input', { bubbles: true }));"
            + " var amount = row.querySelector('input[type=\"number\"]'); amount.value = '100'; amount.dispatchEvent(new Event('input', { bubbles: true }));", 1);
        seen.refusedUnrelated = await redrawnAfter("edit('CL-2')", 2);
        seen.workedOut = await redrawnAfter("calculable = true; var again = document.querySelector('[data-valuation-add=\"0\"] input[type=\"number\"]');"
            + " again.value = '200'; again.dispatchEvent(new Event('input', { bubbles: true }));", 3);
        // The calculation could not be refreshed: the failure stands while the Case records nothing, and goes
        // once a save records the calculation.
        await open('editing=1');
        seen.failed = await redrawnAfter("previewFails = true; calculable = false; press('#f-valuation-add-0'); var row = document.querySelector('[data-valuation-add=\"0\"]');"
            + " var label = row.querySelector('input[type=\"text\"]'); label.value = 'Tow bar'; label.dispatchEvent(new Event('input', { bubbles: true }));"
            + " var amount = row.querySelector('input[type=\"number\"]'); amount.value = '100'; amount.dispatchEvent(new Event('input', { bubbles: true }));", 1);
        seen.recorded = await redrawnAfter("calculable = true; var again = document.querySelector('[data-valuation-add=\"0\"] input[type=\"number\"]');"
            + " again.value = '200'; again.dispatchEvent(new Event('input', { bubbles: true }));", 2);
        seen.opening = await evaluate('state.opening');

        const cannot = 'Cazana cannot value this vehicle: it holds no data for its registration.';
        assert.deepEqual(seen.shown, { notice: cannot, needs: true, preview: null });
        assert.deepEqual(seen.unrelated, { notice: cannot, needs: true, preview: null }, 'Both stand across an unrelated save');
        assert.deepEqual(seen.filled, { notice: null, needs: false, preview: null }, 'Both go once the card drawn afresh holds figures');
        assert.deepEqual(seen.actedOn, { notice: null, needs: false, preview: null }, 'Get valuation pressed again takes the notice away');
        const refusal = 'The deductions exceed the value.', failure = 'The calculation could not be updated.';
        assert.equal(seen.refused.preview, refusal, 'The refusal stands across the save that recorded no calculation');
        assert.equal(seen.refusedUnrelated.preview, refusal, 'and across an unrelated save');
        assert.equal(seen.workedOut.preview, null, 'A calculation worked out takes it away');
        assert.equal(seen.failed.preview, failure, 'The failure stands while no calculation is recorded');
        assert.equal(seen.recorded.preview, null, 'A save that records the calculation takes it away');
        assert.notEqual(seen.opening, 'calc-1');
        return seen;
    });

    await scenario('Open menus stay open and the aside keeps its scroll across a save; an action closes its own menu (2110 item 5)', async seen => {
        await open('editing=1');
        // The ribbon's Actions menu and the aside, drawn afresh by the save's answer and its catch up.
        await evaluate("mark('[data-case-ribbon-actions]'); mark('[data-case-aside]'); document.querySelector('[data-case-actions]').open = true;"
            + " document.querySelector('[data-case-aside]').scrollTop = 150; document.querySelector('[data-report-not-ready] > .panel-body').scrollTop = 60; edit('CL-2')");
        await waitFor("saved().length === 1 && drawn('[data-case-ribbon-actions]') && drawn('[data-case-aside]')");
        await delay(800);
        seen.ribbon = await evaluate("({ actions: document.querySelector('[data-case-actions]').open, aside: document.querySelector('[data-case-aside]').scrollTop,"
            + " list: document.querySelector('[data-report-not-ready] > .panel-body').scrollTop })");
        // The Repair Spec's More menu, in a section the catch up draws afresh.
        await evaluate("mark('#section-estimate'); document.querySelector('[data-estimate-more]').open = true");
        await delay(100);
        await evaluate("edit('CL-3')");
        await waitFor("saved().length === 2 && drawn('#section-estimate')");
        await delay(300);
        seen.section = await evaluate("({ more: document.querySelector('[data-estimate-more]').open, actions: document.querySelector('[data-case-actions]').open })");
        // An action posted from the menu: the whole record drawn afresh, the menu closed.
        await evaluate("document.querySelector('[data-case-actions]').open = true");
        await delay(100);
        await evaluate("mark('[data-case-ribbon-actions]'); press('[data-hold]')");
        await waitFor("drawn('[data-case-ribbon-actions]')");
        await delay(300);
        seen.action = await evaluate("({ actions: document.querySelector('[data-case-actions]').open })");

        assert.equal(seen.ribbon.actions, true, 'The Actions menu stands open after the save');
        assert.equal(seen.ribbon.aside, 150, 'The aside keeps its scroll');
        assert.equal(seen.ribbon.list, 60, 'The Report not ready list keeps its scroll');
        assert.equal(seen.section.more, true, "The Repair Spec's More menu stands open after its section is drawn afresh");
        assert.equal(seen.section.actions, false, 'One menu stands open at a time');
        assert.equal(seen.action.actions, false, 'The menu whose action ran is closed');
        return seen;
    });

    await scenario('Arrow keys move along a tab strip drawn again by a redraw, and one tab along the Report tabs (2110 item 6)', async seen => {
        await open('editing=1');
        await evaluate("document.getElementById('tab-report').focus(); pressKey('ArrowRight')");
        seen.report = await evaluate("({ focused: document.activeElement.id, fee: !document.querySelector('[data-report-pane=\"fee\"]').hidden })");
        await evaluate("document.getElementById('spec-e1').focus(); pressKey('ArrowRight')");
        seen.asDrawn = await evaluate('document.activeElement.id');
        await evaluate("mark('#section-estimate'); edit('CL-2')");
        await waitFor("saved().length === 1 && drawn('#section-estimate')");
        await delay(300);
        await evaluate("document.getElementById('spec-e1').focus(); pressKey('ArrowRight')");
        seen.redrawn = await evaluate("({ focused: document.activeElement.id, tabindex: [document.getElementById('spec-e1').getAttribute('tabindex'), document.getElementById('spec-e2').getAttribute('tabindex')] })");

        assert.equal(seen.report.focused, 'tab-fee', 'ArrowRight on Report moves to Fee, once');
        assert.equal(seen.report.fee, true);
        assert.equal(seen.asDrawn, 'spec-e2', "The Repair Spec's tabs move as the page drew them");
        assert.equal(seen.redrawn.focused, 'spec-e2', "The Repair Spec's tabs drawn afresh move on the arrow keys");
        assert.deepEqual(seen.redrawn.tabindex, ['-1', '0'], 'Only the focused tab is in the Tab order');
        return seen;
    });

    // The Case alert check (v61). The server's part, which alerts the read lists, is covered by
    // CaseAlertsWebTests; these cover what the page does with the answer.
    const checkShown = () => waitFor("shown('case-alert-check-dialog')");
    const posted = count => waitFor(`posts() === ${count}`);
    const checkAt = () => evaluate("({ check: shown('case-alert-check-dialog'), composer: shown('case-send-report-dialog'), posts: posts(), reads: reads(), focus: focused() })");
    // A key as the keyboard sends it, so the browser's own focus movement happens unless the page stops it.
    const tab = async shift => {
        const event = { key: 'Tab', code: 'Tab', windowsVirtualKeyCode: 9, nativeVirtualKeyCode: 9, modifiers: shift ? 8 : 0 };
        await send('Input.dispatchKeyEvent', { type: 'keyDown', ...event });
        await send('Input.dispatchKeyEvent', { type: 'keyUp', ...event });
    };

    await scenario('With no alert standing, Generate report posts and Send report opens the composer, unasked (v61)', async () => {
        await open('check=1&editing=1&alerts=0');
        await evaluate("mark('#section-report'); activate('#generate')");
        await posted(1);
        await waitFor("drawn('#section-report')");
        await delay(300);
        await evaluate("activate('#send-head')");
        await waitFor("shown('case-send-report-dialog')");
        const state = await checkAt();
        assert.deepEqual([state.check, state.composer, state.posts, state.reads], [false, true, 1, 2]);
        return state;
    });

    await scenario('Generate report shows the standing alerts; Go back and Escape post nothing and return focus; going on posts once (v61)', async seen => {
        await open('check=1');
        await evaluate("activate('#generate')");
        await checkShown();
        seen.asked = await checkAt();
        seen.words = await evaluate("({ go: document.querySelector('[data-alert-check-go]').textContent, busy: !!document.querySelector('#generate[data-busy]') })");
        await evaluate("press('#go-back')");
        await delay(400);
        seen.back = await checkAt();
        await evaluate("activate('#generate')");
        await checkShown();
        await evaluate("pressKey('Escape')");
        await delay(400);
        seen.escaped = await checkAt();
        await evaluate("activate('#generate')");
        await checkShown();
        await evaluate("press('[data-alert-check-go]')");
        await posted(1);
        await delay(600);
        seen.on = await checkAt();

        assert.equal(seen.asked.posts, 0, 'Nothing is posted while the check stands');
        assert.equal(seen.asked.focus, 'case-alert-check-dialog-title');
        assert.deepEqual(seen.words, { go: 'Generate report', busy: false });
        assert.deepEqual([seen.back.check, seen.back.posts, seen.back.focus], [false, 0, 'generate']);
        assert.deepEqual([seen.escaped.check, seen.escaped.posts, seen.escaped.focus], [false, 0, 'generate']);
        assert.deepEqual([seen.on.check, seen.on.posts, seen.on.reads], [false, 1, 3]);
        return seen;
    });

    await scenario('Send report from the Report head and from Next action waits for the check, and focus returns to the button pressed (v61)', async seen => {
        await open('check=1&editing=1');
        for (const opener of ['send-head', 'send-next']) {
            const at = seen[opener] = {};
            await evaluate(`activate('#${opener}')`);
            await checkShown();
            at.asked = await checkAt();
            await evaluate("press('#go-back')");
            await delay(300);
            at.back = await checkAt();
            await evaluate(`activate('#${opener}')`);
            await checkShown();
            await evaluate("press('[data-alert-check-go]')");
            await waitFor("shown('case-send-report-dialog')");
            at.on = await checkAt();
            await evaluate("press('[data-dialog=\"case-send-report-dialog\"] [data-dialog-close]')");
            await delay(300);
            at.closed = await checkAt();

            assert.deepEqual([at.asked.check, at.asked.composer], [true, false], 'The composer waits for the check');
            assert.deepEqual([at.back.check, at.back.composer, at.back.focus], [false, false, opener]);
            assert.deepEqual([at.on.check, at.on.composer, at.on.focus], [false, true, 'composer-subject']);
            assert.deepEqual([at.closed.composer, at.closed.focus], [false, opener]);
        }
        return seen;
    });

    await scenario('Generate report asks only once an unsent change has landed, and posts after it (v61)', async seen => {
        await open('check=1&editing=1');
        await evaluate("holding.save = true; edit('CL-2'); activate('#generate')");
        await delay(400);
        seen.waiting = await checkAt();
        await evaluate("release('save')");
        await checkShown();
        seen.asked = await checkAt();
        await evaluate("press('[data-alert-check-go]')");
        await posted(1);
        seen.order = await evaluate("trace.filter(function (entry) { return entry.type === 'fetch'; }).map(function (entry) {"
            + " return entry.save ? 'save' : entry.section === 'alert-check' ? 'check' : entry.url.indexOf('handler=GenerateReport') >= 0 ? 'generate' : null; }).filter(Boolean)");

        assert.deepEqual([seen.waiting.check, seen.waiting.reads, seen.waiting.posts], [false, 0, 0]);
        assert.equal(seen.asked.posts, 0);
        assert.deepEqual(seen.order, ['save', 'check', 'generate']);
        return seen;
    });

    await scenario('A redraw while the alerts are read asks again in the dialog drawn afresh (v61)', async seen => {
        await open('check=1');
        await evaluate("holding['alert-check'] = true; activate('#generate')");
        await waitFor("(held['alert-check'] || []).length === 1");
        await evaluate("mark('[data-case-ribbon-actions]'); press('[data-hold]')");
        await waitFor("drawn('[data-case-ribbon-actions]')");
        await delay(300);
        await evaluate("release('alert-check')");
        await checkShown();
        seen.asked = await checkAt();
        await evaluate("press('[data-alert-check-go]')");
        await posted(1);
        await delay(400);
        seen.on = await checkAt();

        assert.deepEqual([seen.asked.reads, seen.asked.posts], [2, 0]);
        assert.deepEqual([seen.on.check, seen.on.posts], [false, 1]);
        return seen;
    });

    await scenario('A second press while the alerts are read asks once and posts once (v61)', async seen => {
        await open('check=1');
        await evaluate("holding['alert-check'] = true; activate('#generate')");
        await waitFor("(held['alert-check'] || []).length === 1");
        await evaluate("press('#generate')");
        await delay(200);
        seen.pressed = await evaluate("({ busy: !!document.querySelector('#generate[data-busy]'), reads: reads(), posts: posts() })");
        await evaluate("release('alert-check')");
        await checkShown();
        await evaluate("press('[data-alert-check-go]')");
        await posted(1);
        await delay(400);
        seen.on = await checkAt();

        assert.deepEqual(seen.pressed, { busy: true, reads: 1, posts: 0 });
        assert.deepEqual([seen.on.posts, seen.on.reads], [1, 1]);
        return seen;
    });

    await scenario('A read that fails goes straight on (v61)', async seen => {
        await open('check=1');
        await evaluate("failing['alert-check'] = true; activate('#generate')");
        await posted(1);
        seen.generate = await checkAt();
        await open('check=1&editing=1');
        await evaluate("failing['alert-check'] = true; activate('#send-head')");
        await waitFor("shown('case-send-report-dialog')");
        seen.send = await checkAt();

        assert.deepEqual([seen.generate.check, seen.generate.posts], [false, 1]);
        assert.deepEqual([seen.send.check, seen.send.composer], [false, true]);
        return seen;
    });

    await scenario('A read that does not answer goes straight on after its limit, and the late answer changes nothing (v61)', async seen => {
        await open('check=1');
        await evaluate("holding['alert-check'] = true; activate('#generate')");
        await delay(3000);
        seen.before = await checkAt();
        await delay(2500);
        seen.after = await checkAt();
        await evaluate("release('alert-check')");
        await delay(400);
        seen.late = await checkAt();
        await open('check=1&editing=1');
        await evaluate("holding['alert-check'] = true; activate('#send-head')");
        await delay(5500);
        seen.send = await checkAt();
        await evaluate("release('alert-check')");
        await delay(400);
        seen.sendLate = await checkAt();

        assert.deepEqual([seen.before.check, seen.before.posts], [false, 0]);
        assert.deepEqual([seen.after.check, seen.after.posts], [false, 1]);
        assert.deepEqual([seen.late.check, seen.late.posts], [false, 1]);
        assert.deepEqual([seen.send.check, seen.send.composer], [false, true]);
        assert.deepEqual([seen.sendLate.check, seen.sendLate.composer], [false, true]);
        return seen;
    });

    await scenario('A press after an unanswered read asks afresh, and the first answer arriving late changes nothing (v61)', async seen => {
        const words = "Array.prototype.map.call(document.querySelectorAll('[data-dialog=\"case-alert-check-dialog\"] .alert-popup-text'), function (item) { return item.textContent; })";
        await open('check=1&editing=1');
        await evaluate("standing = ['First answer.']; holding['alert-check'] = true; activate('#send-head')");
        await delay(5500);
        await evaluate("press('[data-dialog=\"case-send-report-dialog\"] [data-dialog-close]')");
        // The first read is still held; the second press is answered at once, with another alert.
        await evaluate("standing = ['Second answer.']; holding['alert-check'] = false; activate('#send-head')");
        await checkShown();
        seen.second = await checkAt();
        seen.secondWords = await evaluate(words);
        await evaluate("release('alert-check')");
        await delay(400);
        seen.late = await checkAt();
        seen.lateWords = await evaluate(words);

        assert.deepEqual([seen.second.reads, seen.secondWords], [2, ['Second answer.']]);
        assert.deepEqual([seen.late.check, seen.late.composer, seen.lateWords], [true, false, ['Second answer.']]);
        return seen;
    });

    await scenario('Tab and Shift+Tab stay inside the check from its heading, with real key presses (v61)', async seen => {
        await open('check=1&editing=1');
        await evaluate("activate('#send-head')");
        await checkShown();
        seen.start = await evaluate('focused()');
        await tab(true);
        seen.back = await evaluate('focused()');
        await tab(false);
        seen.wrapped = await evaluate('focused()');
        await tab(true);
        seen.wrappedBack = await evaluate('focused()');
        await evaluate("document.getElementById('case-alert-check-dialog-title').focus()");
        await tab(false);
        seen.forward = await evaluate('focused()');

        seen.held = await evaluate('heldTabs');

        // Headless Chrome has no address bar for focus to leave to, so where focus ends up does not
        // alone show the page kept it: Shift+Tab from the heading must be held by the page itself, and
        // Tab from the heading left to the browser, which moves on to Close.
        assert.deepEqual(seen, {
            start: 'case-alert-check-dialog-title', back: 'go-on', wrapped: 'dialog-close',
            wrappedBack: 'go-on', forward: 'dialog-close', held: [true, true, true, false]
        });
        return seen;
    });

    await scenario('A long unbroken alert wraps inside the check at 760px (v61)', async seen => {
        await send('Emulation.setDeviceMetricsOverride', { width: 760, height: 1000, deviceScaleFactor: 1, mobile: false });
        try {
            await open('check=1&alerts=long&styles=1');
            await evaluate("activate('#generate')");
            await checkShown();
            seen.box = await evaluate("(function () { var dialog = document.querySelector('[data-dialog=\"case-alert-check-dialog\"] .dialog');"
                + " var words = dialog.querySelector('.alert-popup-text'); return { dialog: dialog.scrollWidth - dialog.clientWidth,"
                + " words: words.scrollWidth - words.clientWidth, length: words.textContent.length, lines: words.getBoundingClientRect().height > 60 }; })()");
        } finally {
            await send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 800, deviceScaleFactor: 1, mobile: false });
        }
        assert.deepEqual(seen.box, { dialog: 0, words: 0, length: 500, lines: true });
        return seen;
    });

    const pinsAt = () => evaluate('pins()');
    const pinPosts = count => waitFor(`pins().posts.length === ${count} && !document.querySelector('[data-inplace-submitting]')`);
    const enter = async () => {
        await send('Input.dispatchKeyEvent', { type: 'rawKeyDown', key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13 });
        await send('Input.dispatchKeyEvent', { type: 'char', key: 'Enter', text: '\r' });
        await send('Input.dispatchKeyEvent', { type: 'keyUp', key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13 });
    };

    await scenario('Unpinning is said once by a toast with Undo, which pins the note again at the top (v60)', async seen => {
        await open('pins=1&section=notes&styles=1');
        await evaluate("mouse('[data-unpin-aside-note=\"n2\"]')");
        await pinPosts(1);
        seen.unpinned = await pinsAt();
        await delay(1100);
        await evaluate("mouse('[data-unpin-aside-note=\"n3\"]')");
        await pinPosts(2);
        seen.twice = await pinsAt();
        await evaluate("mouse('.toast--undo button')");
        await pinPosts(3);
        seen.undone = await pinsAt();

        assert.deepEqual([seen.unpinned.card, seen.unpinned.notice, seen.unpinned.toasts, seen.unpinned.focus],
            [['n1', 'n3'], '', ['Note unpinned. [Undo]'], 'BODY']);
        assert.deepEqual(seen.twice.toasts, ['Note unpinned. [Undo]', 'Note unpinned. [Undo]'], 'Each unpin keeps its own Undo');
        assert.deepEqual([seen.undone.card, seen.undone.notice], [['n2', 'n1'], '']);
        assert.deepEqual(seen.undone.posts, ['n2 unpinned press-n2', 'n3 unpinned press-n3', 'n2 pinned undo-n2']);
        assert.ok(seen.undone.toasts.includes('Note pinned to sidebar.'));
        return seen;
    });

    await scenario('A keyboard unpin lands on Undo and Undo back on the pin; a Notes row keeps its focus (v60)', async seen => {
        await open('pins=1&section=notes&styles=1');
        await evaluate("document.querySelector('[data-unpin-aside-note=\"n2\"]').focus()");
        await enter();
        await pinPosts(1);
        seen.unpinned = await pinsAt();
        await delay(8600);
        seen.held = await pinsAt();
        await enter();
        await pinPosts(2);
        seen.undone = await pinsAt();
        await evaluate("document.querySelector('[data-pin-note=\"n3\"]').focus()");
        await enter();
        await pinPosts(3);
        seen.row = await pinsAt();
        await enter();
        await pinPosts(4);
        seen.rowAgain = await pinsAt();

        assert.equal(seen.unpinned.focus, 'undo');
        assert.deepEqual([seen.held.focus, seen.held.toasts], ['undo', ['Note unpinned. [Undo]']], 'Undo stays while it has the focus');
        assert.deepEqual([seen.undone.focus, seen.undone.card[0]], ['card n2', 'n2']);
        assert.deepEqual([seen.row.focus, seen.row.card.includes('n3')], ['row n3', false]);
        assert.deepEqual([seen.rowAgain.focus, seen.rowAgain.card[0]], ['row n3', 'n3']);
        return seen;
    });

    await scenario('A double click on a pin unpins one note, not the one that moves under the pointer (v60)', async seen => {
        await open('pins=1&section=notes&styles=1');
        const spot = await evaluate("(function () { var box = document.querySelector('[data-unpin-aside-note=\"n1\"]').getBoundingClientRect();"
            + " return { x: box.left + box.width / 2, y: box.top + box.height / 2 }; })()");
        const click = async count => {
            await send('Input.dispatchMouseEvent', { type: 'mousePressed', x: spot.x, y: spot.y, button: 'left', clickCount: count });
            await send('Input.dispatchMouseEvent', { type: 'mouseReleased', x: spot.x, y: spot.y, button: 'left', clickCount: count });
        };
        await click(1);
        await pinPosts(1);
        await click(2);
        await delay(300);
        seen.doubled = await pinsAt();
        await delay(900);
        await evaluate("mouse('[data-unpin-aside-note=\"n2\"]')");
        await pinPosts(2);
        seen.later = await pinsAt();

        assert.deepEqual([seen.doubled.card, seen.doubled.posts.length], [['n2', 'n3'], 1]);
        assert.deepEqual(seen.later.card, ['n3'], 'A press after the moment unpins as usual');
        return seen;
    });

    await scenario('A long pinned note is cut with Show more, and a short one is not (v60)', async seen => {
        await open('pins=1&section=notes&styles=1');
        const state = "Array.prototype.map.call(document.querySelectorAll('[data-pin-more]'), function (more) {"
            + " var text = more.parentElement.querySelector('[data-pin-text]');"
            + " return [more.hidden, more.textContent, text.classList.contains('is-clamped'), text.getBoundingClientRect().height < 120]; })";
        seen.cut = await evaluate(state);
        await evaluate("press('[data-pin-more=\"n1\"]')");
        seen.open = await evaluate(state);
        // A redraw keeps what the reader opened.
        await evaluate("mouse('[data-unpin-aside-note=\"n3\"]')");
        await pinPosts(1);
        seen.redrawn = await evaluate(state);

        assert.deepEqual(seen.cut[0], [false, 'Show more', true, true]);
        assert.deepEqual(seen.cut[1], [true, 'Show more', true, true]);
        assert.deepEqual(seen.open[0], [false, 'Show less', false, false]);
        assert.deepEqual(seen.redrawn[0], [false, 'Show less', false, false]);
        return seen;
    });

    await scenario('Record chase opens from the Actions menu and posts in place (v60)', async seen => {
        await open('chase=1&editing=1');
        await evaluate("document.querySelector('[data-case-actions]').open = true; activate('[data-record-chase]')");
        await waitFor("shown('case-chase-dialog')");
        await evaluate("mark('[data-case-ribbon-actions]'); press('#record')");
        await waitFor("drawn('[data-case-ribbon-actions]')");
        seen.sent = await evaluate("({ chases: trace.filter(function (entry) { return entry.chase; }).map(function (entry) { return entry.chase; }),"
            + " dialog: shown('case-chase-dialog') })");

        assert.deepEqual(seen.sent, { chases: ['Claims team'], dialog: false });
        return seen;
    });

    await scenario('A pin press waiting on a save never becomes its reverse when the row is drawn again (v60)', async seen => {
        // The Notes rows are drawn again while the save is held, as another person's pin would leave them.
        const press = async others => {
            await open('pins=1&editing=1&section=notes');
            await evaluate("holding.save = true; edit('CL-2')");
            await waitFor('(held.save || []).length === 1');
            await evaluate("mouse('[data-pin-note=\"n3\"]'); pinned = " + JSON.stringify(others)
                + "; document.querySelector('#section-notes .notes-timeline').outerHTML = noteRows(); release('save')");
            await waitFor("at().version === '2'");
            await delay(600);
            return evaluate("({ posts: pins().posts, busy: document.querySelectorAll('[data-pin-form] [data-busy]').length })");
        };
        seen.unchanged = await press(['n1', 'n2', 'n3']);
        seen.unpinnedElsewhere = await press(['n1', 'n2']);

        assert.deepEqual(seen.unchanged.posts.map(post => post.split(' ').slice(0, 2).join(' ')), ['n3 unpinned']);
        assert.deepEqual(seen.unpinnedElsewhere, { posts: [], busy: 0 }, 'The redrawn row asks to pin, so the Unpin pressed posts nothing');
        return seen;
    });

    await scenario('Urgency keeps its icon through in-place Mark and Clear (2618)', async seen => {
        await open('urgency=1&editing=1');
        const action = "document.querySelector('[data-case-urgency]')";
        const icon = "document.querySelector('[data-case-urgency] use').getAttribute('href')";
        seen.before = await evaluate(icon);
        await evaluate("press('[data-case-urgency]')");
        await waitFor(action + " && " + action + ".textContent.trim() === 'Clear urgent mark' && !" + action + ".hasAttribute('data-busy-complete')");
        seen.marked = await evaluate(icon);
        await evaluate("press('[data-case-urgency]')");
        await waitFor(action + " && " + action + ".textContent.trim() === 'Mark as urgent' && !" + action + ".hasAttribute('data-busy-complete')");
        seen.cleared = await evaluate(icon);
        assert.equal(seen.before, '#icon-zap');
        assert.equal(seen.marked, '#icon-zap');
        assert.equal(seen.cleared, '#icon-zap');
        return seen;
    });

    await scenario('A queued urgency press keeps its intent across a ribbon redraw (2597)', async seen => {
        const press = async (wasUrgent, becomesUrgent) => {
            await open('urgency=1&editing=1&urgent=' + (wasUrgent ? '1' : '0'));
            await evaluate("holding.save = true; edit('CL-2')");
            await waitFor('(held.save || []).length === 1');
            await evaluate("mouse('[data-case-urgency]'); urgent = " + String(becomesUrgent) + "; release('save')");
            await waitFor("at().version === '2'");
            await delay(600);
            return evaluate("({ posts: trace.filter(function (entry) { return entry.urgency; }).map(function (entry) { return entry.urgency; }),"
                + " busy: document.querySelectorAll('#case-urgency-form [data-busy]').length })");
        };
        seen.markReversed = await press(false, true);
        seen.clearReversed = await press(true, false);
        seen.markUnchanged = await press(false, false);
        seen.clearUnchanged = await press(true, true);

        assert.deepEqual(seen.markReversed, { posts: [], busy: 0 });
        assert.deepEqual(seen.clearReversed, { posts: [], busy: 0 });
        assert.deepEqual(seen.markUnchanged.posts, [{ value: 'true', version: '2', operationKey: 'urgent-2' }]);
        assert.deepEqual(seen.clearUnchanged.posts, [{ value: 'false', version: '2', operationKey: 'urgent-2' }]);
        return seen;
    });

    await scenario('An image tag refreshes the lease-free urgency action (2597)', async seen => {
        const tagged = async (setup) => {
            await open('urgency=1&editing=1&section=files&images=report');
            await evaluate(setup + "; press('#tag-image-occ1')");
            await waitFor("at().version === '2'");
            return evaluate("(function () { var form = document.querySelector('#case-urgency-form'); return form && {"
                + " value: form.elements.namedItem('isUrgent').value, version: form.elements.namedItem('expectedVersion').value,"
                + " key: form.elements.namedItem('operationKey').value }; })()");
        };
        seen.fresh = await tagged('');
        await evaluate("press('[data-case-urgency]')");
        await waitFor("trace.some(function (entry) { return entry.urgency; })");
        seen.post = await evaluate("trace.filter(function (entry) { return entry.urgency; })[0].urgency");
        seen.reverse = await tagged('urgent = true');
        seen.removed = await tagged('urgencyAvailable = false');
        seen.restored = await tagged("document.querySelector('#case-urgency-form').remove()");

        assert.deepEqual(seen.fresh, { value: 'true', version: '2', key: 'urgent-2' });
        assert.deepEqual(seen.post, { value: 'true', version: '2', operationKey: 'urgent-2' });
        assert.deepEqual(seen.reverse, { value: 'false', version: '2', key: 'urgent-2' });
        assert.equal(seen.removed, null);
        assert.deepEqual(seen.restored, { value: 'true', version: '2', key: 'urgent-2' });
        return seen;
    });

    // The Repair Spec shares the Undo toast. The 2110 scenario stops before its first Undo (issue 2407),
    // so a removal and its Undo are shown here on their own.
    await scenario('A removed Estimate line offers Undo, which puts it back (v28 P16)', async seen => {
        await open('editing=1');
        await evaluate("press('[data-estimate-grid-body] tr[data-estimate-line] button[name=\"removeLine\"]')");
        seen.removed = await evaluate("({ lines: lines(), toast: (document.querySelector('.toast--undo strong') || {}).textContent,"
            + " button: (document.querySelector('.toast--undo button') || {}).textContent })");
        await evaluate("press('.toast--undo button')");
        seen.undone = await evaluate("({ lines: lines(), toasts: document.querySelectorAll('.toast--undo').length })");

        assert.deepEqual(seen.removed, { lines: ['Wing', 'Door'], toast: 'Line removed', button: 'Undo' });
        assert.deepEqual(seen.undone, { lines: ['Bumper', 'Wing', 'Door'], toasts: 0 });
        return seen;
    });

    const saveTrace = () => evaluate("trace.filter(function (entry) { return entry.save || entry.receipt || entry.page; }).map(function (entry) { return entry.save ? 'save' : entry.receipt ? 'receipt' : 'page'; })");
    const saveIdle = () => waitFor("!document.querySelector('[data-inplace-submitting]') && at().status !== 'Saving'");
    const notRefreshed = 'Your change was saved, but the page could not be refreshed. Reload the page to see it.';
    const notRefreshedSaid = () => evaluate("Array.prototype.map.call(document.querySelectorAll('[data-case-notices] [data-not-refreshed]'), function (e) { return e.textContent.trim(); })");

    await scenario('A link away while Done is posting follows Done once it lands', async () => {
        await open('editing=1&heartbeat=1');
        await evaluate("holding.release = true; press('[data-case-done]'); press('#leave-case');");
        assert.equal(await evaluate("(held.release || []).length"), 1);
        assert.equal(await evaluate("location.pathname"), '/case');
        await evaluate("release('release')");
        await waitFor("location.pathname === '/list' && window.fixtureReady === true");
    });

    await scenario('Cause B: the heartbeat renews the acknowledged lease after the redraw fails', async () => {
        await open('editing=1&heartbeat=1');
        await evaluate("window.separateAck = true; window.failPageReads = 1; holding.save = true; edit('landed'); beatNow();");
        assert.equal(await evaluate("trace.some(function (e) { return e.beatStatus; })"), false);
        await evaluate("release('save')");
        await saveIdle();
        await evaluate("beatNow()");
        assert.deepEqual(await evaluate("trace.filter(function (e) { return e.beatStatus; }).map(function (e) { return [e.beatLease, e.beatStatus]; })"), [['lease-2', 200]]);
        await waitFor("!document.querySelector('[data-not-refreshed]')");
        assert.deepEqual(await saveTrace(), ['save', 'page', 'page']);
        assert.match(await evaluate('at().status'), /^Saved/);
    });

    await scenario('Cause C: a takeover found by the heartbeat after giving up needs one read and ends editing', async () => {
        await open('editing=1&heartbeat=1&styles=1');
        await evaluate("window.separateAck = true; window.failPageReads = 1; edit('landed')");
        await saveIdle();
        await evaluate("editing = false; holding.page = true; beatNow()");
        await waitFor("(held.page || []).length === 1");
        assert.equal(await evaluate("trace.filter(function (e) { return e.beatStatus === 409; }).length"), 1);
        await evaluate("edit('keep to copy'); press('[data-case-done]'); release('page')");
        await waitFor("document.querySelector('[data-case-record]').getAttribute('data-case-editing') === 'false'");
        assert.equal(await evaluate('at().status'), null);
        assert.equal(await evaluate("document.querySelector('#reference').value"), 'keep to copy');
        assert.notEqual(await evaluate("getComputedStyle(document.querySelector('#reference')).display"), 'none');
        await evaluate("beatNow(); edit('no lease')");
        assert.equal(await evaluate("trace.filter(function (e) { return e.beatStatus || e.url && e.url.includes('handler=ReleaseLease'); }).length"), 1);
        assert.deepEqual(await saveTrace(), ['save', 'page', 'page']);
    });

    await scenario('Cause C: a failed takeover read leaves the next heartbeat able to end editing', async () => {
        await open('editing=1&heartbeat=1');
        await evaluate("window.separateAck = true; window.failPageReads = 2; edit('landed')");
        await saveIdle();
        await evaluate("editing = false; beatNow()");
        await waitFor("trace.filter(function (e) { return e.page; }).length === 2");
        assert.equal(await evaluate("document.querySelector('[data-case-record]').getAttribute('data-case-editing')"), 'true');
        await evaluate("beatNow()");
        await waitFor("document.querySelector('[data-case-record]').getAttribute('data-case-editing') === 'false'");
        assert.equal(await evaluate("at().status"), null);
        assert.deepEqual(await evaluate("trace.filter(function (e) { return e.beatStatus; }).map(function (e) { return e.beatStatus; })"), [409, 409]);
        assert.deepEqual(await saveTrace(), ['save', 'page', 'page', 'page']);
    });

    await scenario('Cause B: a failed redraw and a later heartbeat read keep the acknowledgement time', async () => {
        await open('editing=1&heartbeat=1');
        await evaluate("window.minute = 32; Date.prototype.getHours = function () { return 10; }; Date.prototype.getMinutes = function () { return window.minute; };"
            + " window.separateAck = true; window.failPageReads = 1; holding.page = true; edit('landed')");
        await waitFor("(held.page || []).length === 1");
        assert.equal(await evaluate('at().status'), 'Saved 10:32');
        await evaluate("window.minute = 40; release('page')");
        await saveIdle();
        assert.equal(await evaluate('at().status'), 'Saved 10:32');
        assert.deepEqual(await notRefreshedSaid(), [notRefreshed]);
        assert.equal(await evaluate("!!document.querySelector('[data-inplace-error]')"), false);
        await evaluate("window.minute = 45; state.version = 3; beatNow()");
        await waitFor("at().version === '3'");
        assert.deepEqual(await notRefreshedSaid(), []);
        assert.equal(await evaluate('at().status'), 'Saved 10:32');
        assert.deepEqual(await saveTrace(), ['save', 'page', 'page']);
        await evaluate("window.minute = 46; edit('later')");
        await waitFor("at().version === '4'");
        assert.equal(await evaluate('at().status'), 'Saved 10:46');
    });

    await scenario('A slow ordinary redraw still draws Settlement beyond the recovery deadline', async () => {
        await open('editing=1');
        await evaluate("mark('#section-settlement'); holding.page = true; edit('landed')");
        await waitFor("(held.page || []).length === 1");
        await delay(3200);
        await evaluate("release('page')");
        await waitFor("drawn('#section-settlement')");
        assert.deepEqual(await saveTrace(), ['save', 'page']);
        assert.match(await evaluate('at().status'), /^Saved/);
    });

    await scenario('Leaving after a failed read releases the lease unless the tab-close save needs it', async () => {
        for (const queued of [false, true]) {
            await open('editing=1&heartbeat=1');
            await evaluate("window.separateAck = true; failing.page = true; edit('first')");
            await saveIdle();
            await evaluate(queued ? "edit('queued')" : "press('[data-case-done]')");
            await waitFor("trace.filter(function (e) { return e.page; }).length === 2 && at().status !== 'Saving'");
            // Allow the document handler to run, then keep this page to inspect both beacons.
            await evaluate("window.addEventListener('click', function (event) { event.preventDefault(); }, { once: true });"
                + " press('#leave-case'); window.dispatchEvent(new Event('pagehide'));");
            assert.deepEqual(await evaluate("beacons.map(function (e) { return [new URL(e.url, location.href).searchParams.get('handler'), e.lease, e.reference]; })"),
                queued ? [['Save', 'lease-2', 'queued']] : [['ReleaseLeaseBeacon', 'lease-2', null]]);
        }
    });

    await scenario('An ordinary acknowledgement redraws once and a second cell is never a refusal', async () => {
        await open('editing=1');
        await evaluate("holding.save = true; edit('first'); edit('second'); release('save'); holding.save = true;");
        await waitFor("trace.filter(function (entry) { return entry.save; }).length === 2");
        assert.equal(await evaluate("at().status"), 'Saving');
        assert.equal(await evaluate("document.querySelector('[data-lease-line]').classList.contains('is-refused')"), false);
        await evaluate("release('save')");
        await waitFor("at().version === '3' && /^Saved/.test(at().status)");
        assert.deepEqual(await saveTrace(), ['save', 'save', 'page']);
        assert.equal(await evaluate("state.reference"), 'second');
    });

    await scenario('Typing while a save lands keeps the field and never invents a refusal', async () => {
        await open('editing=1');
        await evaluate("holding.save = true; edit('sent'); var field = document.querySelector('#reference'); field.focus(); field.value = 'typing'; release('save');");
        await waitFor("at().version === '2' && /^Saved/.test(at().status)");
        assert.equal(await evaluate("document.querySelector('#reference').value"), 'typing');
        assert.equal(await evaluate('focused()'), 'reference');
        assert.deepEqual(await saveTrace(), ['save', 'page']);
    });

    await scenario('A conflict shows its refusal without asking about the old key', async () => {
        await open('editing=1');
        await evaluate("window.saveConflict = true; window.refuseNextSave = true; edit('keep this');");
        await waitFor("at().status === 'A field could not be saved.'");
        assert.equal((await saveTrace()).includes('receipt'), false);
        assert.equal(await evaluate("document.querySelector('#reference').value"), 'keep this');
    });

    await scenario('Cause B: confirmation and the bank notice survive a failed page read', async () => {
        await open('editing=1');
        await evaluate("window.separateAck = true; window.bankError = 'A field could not be saved.'; failing.page = true; edit('landed');");
        await saveIdle();
        assert.deepEqual(await saveTrace(), ['save', 'page']);
        assert.match(await evaluate('at().status'), /^Saved/);
        assert.equal(await evaluate("document.querySelector('[data-bank-notice]').textContent"), 'A field could not be saved.');
        await evaluate("failing.page = false; edit('later')");
        await waitFor("at().version === '3'");
        assert.deepEqual(await saveTrace(), ['save', 'page', 'page', 'save', 'page']);
        assert.equal(await evaluate("trace.filter(function (e) { return e.save; })[1].saveLease"), 'lease-2');
        assert.equal(await evaluate("document.querySelector('[data-bank-notice]').textContent"), 'A field could not be saved.');
    });

    await scenario('Cause B: a failed read before Done or an action reports the press and keeps the earlier save confirmed', async () => {
        for (const selector of ['[data-case-done]', '[data-hold]']) {
            await open('editing=1');
            await evaluate("window.separateAck = true; failing.page = true; edit('landed')");
            await saveIdle();
            const saved = await evaluate('at().status');
            assert.match(saved, /^Saved/);
            assert.deepEqual(await notRefreshedSaid(), [notRefreshed]);
            assert.equal(await evaluate("!!document.querySelector('[data-inplace-error]')"), false);
            await evaluate(`press('${selector}')`);
            await waitFor("document.querySelector('[data-case-notices] [data-inplace-error]')");
            assert.equal(await evaluate("document.querySelector('[data-inplace-error]').textContent"), 'The server could not confirm the action.');
            assert.equal(await evaluate('at().status'), saved);
            assert.equal(await evaluate("trace.some(function (e) { return e.url && /handler=(ReleaseLease|Hold)/.test(e.url); })"), false);
            assert.deepEqual(await saveTrace(), ['save', 'page', 'page']);
        }
    });

    await scenario('Cause B: a failed read before sending keeps the edit without looping', async () => {
        await open('editing=1');
        await evaluate("window.separateAck = true; failing.page = true; edit('saved')");
        await saveIdle();
        await evaluate("edit('deferred')");
        await waitFor("at().status === 'The server could not confirm the action.'");
        assert.deepEqual(await saveTrace(), ['save', 'page', 'page']);
        assert.equal(await evaluate("document.querySelector('#reference').value"), 'deferred');
        await evaluate("failing.page = false; edit('latest')");
        await waitFor("at().version === '3' && /^Saved/.test(at().status)");
        assert.deepEqual(await saveTrace(), ['save', 'page', 'page', 'page', 'save', 'page']);
        assert.equal(await evaluate("state.reference"), 'latest');
        assert.equal(await evaluate("trace.filter(function (e) { return e.save; })[1].saveLease"), 'lease-2');
    });

    await scenario('Cause B: the beat reading again for a held edit does not report it twice', async () => {
        await open('editing=1&heartbeat=1');
        await evaluate("window.separateAck = true; failing.page = true; edit('saved')");
        await saveIdle();
        await evaluate("edit('deferred')");
        await waitFor("at().status === 'The server could not confirm the action.'");
        await evaluate("window.toasts = 0; var toast = window.pegasusToast;"
            + " window.pegasusToast = function (words, tone) { window.toasts++; toast(words, tone); }; beatNow()");
        await waitFor("trace.filter(function (e) { return e.page; }).length === 3 && at().status === 'The server could not confirm the action.'");
        assert.equal(await evaluate('window.toasts'), 0);
        await evaluate("failing.page = false; beatNow()");
        await waitFor("at().version === '3' && /^Saved/.test(at().status)");
        assert.equal(await evaluate("state.reference"), 'deferred');
    });

    await scenario('Cause B: a stalled page body is aborted without downgrading the acknowledgement', async () => {
        await open('editing=1');
        await evaluate("window.separateAck = true; window.stallPageBody = true; edit('confirmed')");
        await waitFor("trace.some(function (e) { return e.page && e.aborted; })");
        await saveIdle();
        assert.match(await evaluate('at().status'), /^Saved/);
        assert.deepEqual(await saveTrace(), ['save', 'page']);
    });

    await scenario('Cause C: a takeover before the next send ends editing and drops waiting actions', async () => {
        await open('editing=1&styles=1');
        await evaluate("window.separateAck = true; window.failPageReads = 1; edit('landed');");
        await saveIdle();
        await evaluate("editing = false; holding.page = true; edit('keep for copying'); press('[data-case-done]'); release('page');");
        await waitFor("document.querySelector('[data-case-record]').getAttribute('data-case-editing') === 'false'");
        assert.equal(await evaluate("at().status"), null);
        assert.equal(await evaluate("document.querySelector('#reference').value"), 'keep for copying');
        assert.notEqual(await evaluate("getComputedStyle(document.querySelector('#reference')).display"), 'none');
        assert.deepEqual(await saveTrace(), ['save', 'page', 'page']);
        assert.equal(await evaluate("trace.some(function (e) { return e.url && e.url.includes('handler=ReleaseLease'); })"), false);
        await evaluate("press('[data-case-edit]')");
        await waitFor("document.querySelector('[data-case-done]')");
        await evaluate("edit('new session')");
        await waitFor("at().version === '3'");
    });

    await scenario('Cause E: sign-in and denied receipts stop once without a page read or further save', async () => {
        for (const refusal of ['window.signIn = true', 'window.receiptStatus = 401', 'window.receiptStatus = 403', 'window.receiptStatus = 404']) {
            await open('editing=1');
            await evaluate(refusal + "; window.loseSaveAnswer = true; edit('landed')");
            await waitFor("at().status === 'The action is unavailable or no longer permitted.'");
            await evaluate("edit('later'); press('[data-case-done]')");
            assert.deepEqual(await saveTrace(), ['save', 'receipt']);
            assert.equal(await evaluate("at().status"), 'The action is unavailable or no longer permitted.');
        }
    });

    await scenario('Cause E: a denied pre-send read cannot be followed by another read or write', async () => {
        await open('editing=1');
        await evaluate("window.saveNeverArrived = true; edit('first')");
        await waitFor("document.querySelector('[data-inplace-error]')");
        await evaluate("window.pageStatus = 403; edit('second')");
        await waitFor("at().status === 'The action is unavailable or no longer permitted.'");
        await evaluate("edit('third')");
        assert.deepEqual(await saveTrace(), ['save', 'receipt', 'receipt', 'receipt', 'receipt', 'page']);
    });

    await scenario('Cause E: a newer Case version wins while the receipt is in flight', async () => {
        // Include the editor header so both posts exercise the unchanged spec, including its blank row.
        await open('editing=1&lost-estimate=1');
        await evaluate("holding.receipt = true; window.loseSaveAnswer = true; edit('first');");
        await waitFor("(held.receipt || []).length === 1");
        await evaluate("state.version = 5; state.lease = 'lease-5'; edit('second'); release('receipt');");
        await waitFor("at().version === '6'");
        assert.deepEqual(await evaluate("trace.filter(function (e) { return e.save; }).map(function (e) { return [e.expected, e.saveLease]; })"),
            [['1', 'lease-1'], ['5', 'lease-5']]);
        assert.deepEqual(await evaluate("saved().map(function (e) { return e.postedLines.map(function (line) { return line.id; }); })"),
            [['L1', 'L2', 'L3'], ['L1', 'L2', 'L3']]);
        assert.deepEqual(await saveTrace(), ['save', 'receipt', 'page', 'save', 'page']);
    });

    await scenario('Cause E: a save that never arrived is not resent and the page remains usable', async () => {
        await open('editing=1');
        await evaluate("window.saveNeverArrived = true; var box = document.querySelector('#reference'); box.value = 'kept'; box.dispatchEvent(new Event('change', { bubbles: true }));");
        await waitFor("trace.filter(function (entry) { return entry.receipt; }).length === 4 && document.querySelector('#case-edit-form [name=operationKey]').value === 'fresh-after-miss'");
        assert.equal(await evaluate("trace.filter(function (entry) { return entry.save; }).length"), 1);
        assert.equal(await evaluate("document.querySelector('#reference').value"), 'kept');
        assert.equal(await evaluate("document.querySelector('#case-edit-form [name=operationKey]').value"), 'fresh-after-miss');
        await evaluate("var box = document.querySelector('#reference'); box.value = 'next'; box.dispatchEvent(new Event('change', { bubbles: true }));");
        await waitFor("trace.filter(function (entry) { return entry.save; }).length === 2");
        var keys = await evaluate("trace.filter(function (entry) { return entry.save; }).map(function (entry) { return entry.operationKey; })");
        assert.notEqual(keys[0], keys[1]);
    });

    await scenario('Cause E: a lost answer is checked without applying its save twice', async () => {
        await open('editing=1');
        await evaluate("window.loseSaveAnswer = true; var box = document.querySelector('#reference'); box.value = 'landed'; box.dispatchEvent(new Event('change', { bubbles: true }));");
        await waitFor("trace.some(function (entry) { return entry.receipt; }) && at().version === '2'");
        assert.equal(await evaluate("trace.filter(function (entry) { return entry.save; }).length"), 1);
        assert.equal(await evaluate("document.querySelector('#reference').value"), 'landed');
    });

    // The server routes an address without regard to case, so a Case opened at /CASE answers from /case.
    await scenario('Cause E: a Case opened at an address in another letter case saves and stays in editing', async () => {
        const marker = 'fixture=' + ++navigation;
        await send('Page.navigate', { url: origin + '/CASE?' + marker + '&editing=1' });
        await waitFor(`location.search.indexOf('${marker}') >= 0 && window.fixtureReady === true`);
        await evaluate("var box = document.querySelector('#reference'); box.value = 'first'; box.dispatchEvent(new Event('change', { bubbles: true }));");
        await waitFor("trace.filter(function (entry) { return entry.save; }).length === 1 && at().version === '2'");
        assert.equal(await evaluate("document.querySelector('[data-lease-line]').classList.contains('is-refused')"), false);
        await evaluate("var box = document.querySelector('#reference'); box.value = 'second'; box.dispatchEvent(new Event('change', { bubbles: true }));");
        await waitFor("trace.filter(function (entry) { return entry.save; }).length === 2 && at().version === '3'");
        assert.equal(await evaluate("location.pathname"), '/CASE');
        assert.equal(await evaluate("trace.filter(function (entry) { return entry.receipt; }).length"), 0);
        assert.match(await evaluate("document.querySelector('[data-lease-line]').textContent"), /Saved/);
    });

    await scenario('Cause E: receipt failures stop after bounded retries', async () => {
        await open('editing=1');
        await evaluate("failing.receipt = true; window.saveNeverArrived = true; var box = document.querySelector('#reference'); box.value = 'kept'; box.dispatchEvent(new Event('change', { bubbles: true }));");
        await waitFor("trace.filter(function (entry) { return entry.receipt; }).length === 4 && document.querySelector('[data-inplace-error]')");
        await evaluate("var box = document.querySelector('#reference'); box.value = 'later'; box.dispatchEvent(new Event('change', { bubbles: true }));");
        await waitFor("trace.filter(function (entry) { return entry.save; }).length === 2");
        assert.equal(await evaluate("document.querySelector('#reference').value"), 'later');
    });

    await scenario('Cause E: later estimate edits stay while other sections save', async () => {
        await open('editing=1&lost-estimate=1&section=estimate');
        await evaluate("window.loseSaveAnswer = true; press('[data-estimate-grid-body] tr[data-estimate-line] button[name=removeLine]'); var box = document.querySelector('#reference'); box.value = 'first'; box.dispatchEvent(new Event('change', { bubbles: true }));");
        await waitFor("trace.some(function (entry) { return entry.receipt; }) && document.querySelector('[data-estimate-unconfirmed]')");
        var kept = await evaluate('lines()');
        assert.equal(await evaluate("trace.filter(function (entry) { return entry.save; }).length"), 1);
        await evaluate("var box = document.querySelector('#reference'); box.value = 'second'; box.dispatchEvent(new Event('change', { bubbles: true }));");
        await waitFor("trace.some(function (entry) { return entry.save && !entry.estimatePosted; })");
        assert.deepEqual(await evaluate('lines()'), kept);
        assert.equal(await evaluate("trace.filter(function (entry) { return entry.save && !entry.estimatePosted; }).every(function (entry) { return entry.postedLines.length === 0; })"), true);
    });

    await scenario('Cause E: a leaving beacon keeps the Case edit and omits a blocked estimate', async () => {
        await open('editing=1&lost-estimate=1&section=estimate');
        await evaluate("window.loseSaveAnswer = true; press('[data-estimate-grid-body] tr[data-estimate-line] button[name=removeLine]'); edit('first');");
        await waitFor("document.querySelector('[data-estimate-unconfirmed]')");
        await saveIdle();
        await evaluate("Object.defineProperty(navigator, 'sendBeacon', { configurable: true, value: function (url, body) { window.leaving = body; return true; } });"
            + " holding.save = true; edit('queued'); window.dispatchEvent(new Event('pagehide'));");
        assert.equal(await evaluate("leaving.get('reference')"), 'queued');
        assert.equal(await evaluate("leaving.has('estimateName') || leaving.has('estimateId') || leaving.has('lineId')"), false);
        assert.equal(await evaluate("!!leaving.get('operationKey') && trace.filter(function (e) { return e.save; }).every(function (e) { return e.operationKey !== leaving.get('operationKey'); })"), true);
        await evaluate("release('save')");
        await saveIdle();
    });

    await scenario('Cause E: a blocked estimate abandons a queued Done', async () => {
        await open('editing=1&lost-estimate=1&section=estimate');
        await evaluate("holding.receipt = true; window.loseSaveAnswer = true; press('[data-estimate-grid-body] tr[data-estimate-line] button[name=removeLine]'); edit('first');");
        await waitFor("trace.some(function (entry) { return entry.receipt; })");
        await evaluate("press('[data-case-done]'); release('receipt');");
        await waitFor("document.querySelector('[data-estimate-unconfirmed]')");
        assert.equal(await evaluate("trace.filter(function (entry) { return entry.save; }).length"), 1);
        assert.equal(await evaluate("trace.some(function (entry) { return entry.url && entry.url.indexOf('handler=ReleaseLease') >= 0; })"), false);
    });

    await scenario('Cause E: a blocked estimate keeps its warning while a queued Case edit saves', async () => {
        await open('editing=1&lost-estimate=1&section=estimate');
        await evaluate("holding.receipt = true; window.loseSaveAnswer = true; press('[data-estimate-grid-body] tr[data-estimate-line] button[name=removeLine]'); edit('first');");
        await waitFor("trace.some(function (entry) { return entry.receipt; })");
        await evaluate("edit('queued'); release('receipt');");
        await waitFor("trace.filter(function (entry) { return entry.save; }).length === 2 && document.querySelector('[data-estimate-unconfirmed]')");
        assert.equal(await evaluate("trace.filter(function (entry) { return entry.save; })[1].estimatePosted"), false);
        assert.doesNotMatch(await evaluate("document.querySelector('[data-lease-line]').textContent"), /Saved/);
        assert.equal(await evaluate("state.reference"), 'queued');
    });

    await scenario('Cause E: an unchanged estimate is not blocked when the receipt is unavailable', async () => {
        await open('editing=1&lost-estimate=1&section=estimate');
        await evaluate("failing.receipt = true; window.saveNeverArrived = true; edit('kept');");
        await waitFor("trace.filter(function (entry) { return entry.receipt; }).length === 4 && document.querySelector('[data-inplace-error]')");
        assert.equal(await evaluate("!!document.querySelector('[data-estimate-unconfirmed]')"), false);
        await evaluate("var box = document.querySelector('[name=estimateName]'); box.value = 'Changed'; box.dispatchEvent(new Event('change', { bubbles: true }));");
        await waitFor("trace.filter(function (entry) { return entry.save; }).length === 2");
        assert.equal(await evaluate("trace.filter(function (entry) { return entry.save; })[1].estimatePosted"), true);
    });

    await scenario('Cause E: a lost estimate mapping stays visible through later saves', async () => {
        await open('editing=1&lost-estimate=1&section=estimate');
        await evaluate("failing.receipt = true; window.saveNeverArrived = true; press('[data-estimate-grid-body] tr[data-estimate-line] button[name=removeLine]'); edit('first');");
        await waitFor("trace.filter(function (entry) { return entry.receipt; }).length === 4 && document.querySelector('[data-estimate-unconfirmed]')");
        await evaluate("edit('second');");
        await waitFor("trace.filter(function (entry) { return entry.save; }).length === 2");
        assert.equal(await evaluate("!!document.querySelector('[data-estimate-unconfirmed]')"), true);
        assert.equal(await evaluate("trace.filter(function (entry) { return entry.save; })[1].estimatePosted"), false);
    });

    await scenario('Cause B: after failed reads a queued hidden edit is sent on fresh authority', async () => {
        await open('editing=1');
        await evaluate("window.separateAck = true; window.failPageReads = 1; holding.save = true; edit('first');");
        await waitFor("trace.some(function (entry) { return entry.save; })");
        await evaluate("var hidden = document.createElement('input'); hidden.type = 'hidden'; hidden.name = 'queuedDamage'; hidden.value = 'mark'; document.querySelector('#case-edit-form').appendChild(hidden); hidden.dispatchEvent(new Event('input', { bubbles: true })); release('save');");
        await waitFor("trace.filter(function (entry) { return entry.save; }).length === 2");
        var saves = await evaluate("trace.filter(function (entry) { return entry.save; }).map(function (entry) { return { key: entry.operationKey, damage: entry.queuedDamage }; })");
        assert.deepEqual(await saveTrace(), ['save', 'page', 'page', 'save', 'page']);
        assert.equal(saves[1].damage, 'mark');
        assert.notEqual(saves[0].key, saves[1].key);
    });

    await scenario('Cause B: the fresh read settles a committed photo before the queued edit', async () => {
        await open('editing=1&section=files');
        await evaluate("window.separateAck = true; window.failPageReads = 1; holding.save = true; press('[data-preparation-rotate]');");
        await waitFor("(held.save || []).length === 1");
        await evaluate("edit('queued'); release('save');");
        await waitFor("trace.filter(function (entry) { return entry.save; }).length === 2");
        assert.equal(await evaluate("trace.filter(function (entry) { return entry.save; })[1].refused"), false);
        assert.equal(await evaluate("trace.filter(function (entry) { return entry.save; })[1].edits"), '');
        assert.deepEqual(await saveTrace(), ['save', 'page', 'page', 'save', 'page']);
    });

    await scenario('Cause E: a changed hidden labour rate blocks the estimate', async () => {
        await open('editing=1&lost-estimate=1&section=estimate');
        await evaluate("failing.receipt = true; window.saveNeverArrived = true; var rate = document.querySelector('[name=estimateLabourRate]'); rate.value = '50'; rate.dispatchEvent(new Event('input', { bubbles: true })); edit('first');");
        await waitFor("trace.filter(function (entry) { return entry.receipt; }).length === 4 && document.querySelector('[data-estimate-unconfirmed]')");
        assert.doesNotMatch(await evaluate("document.querySelector('[data-lease-line]').textContent"), /Saved/);
    });

    await scenario('Cause E: Done then Edit draws the estimate afresh and unblocks it', async () => {
        await open('editing=1&lost-estimate=1&section=estimate');
        await evaluate("failing.receipt = true; window.saveNeverArrived = true; press('[data-estimate-grid-body] tr[data-estimate-line] button[name=removeLine]'); edit('first');");
        await waitFor("trace.filter(function (entry) { return entry.receipt; }).length === 4 && document.querySelector('[data-estimate-unconfirmed]')");
        await evaluate("press('[data-case-done]')");
        await waitFor("document.querySelector('[data-case-edit]')");
        await evaluate("press('[data-case-edit]')");
        await waitFor("document.querySelector('[name=estimateName]')");
        await evaluate("var box = document.querySelector('[name=estimateName]'); box.value = 'Changed'; box.dispatchEvent(new Event('change', { bubbles: true }));");
        await waitFor("trace.filter(function (entry) { return entry.save; }).length === 2");
        assert.equal(await evaluate("trace.filter(function (entry) { return entry.save; })[1].estimatePosted"), true);
        assert.equal(await evaluate("!!document.querySelector('[data-estimate-unconfirmed]')"), false);
    });

    // Look up DVLA & MOT pressed with a real mouse straight from the registration's box (issue 2951). The
    // question opens as the button goes down, so the browser gives the button no click.
    const spotOf = selector => evaluate(`(function () { var box = document.querySelector('${selector}').getBoundingClientRect();`
        + ' return { x: box.left + box.width / 2, y: box.top + box.height / 2 }; })()');
    const mouseAt = (type, spot, clickCount = 1) => send('Input.dispatchMouseEvent', { type, x: spot.x, y: spot.y, button: 'left', clickCount });
    const clickOn = async selector => {
        const spot = await spotOf(selector);
        await mouseAt('mousePressed', spot); await delay(60); await mouseAt('mouseReleased', spot);
    };
    const typeRegistration = async value => {
        await open('editing=1&section=vehicle&styles=1&registration=1');
        await settled();
        await evaluate("(function () { var box = document.getElementById('edit-registration'); box.focus(); box.select(); })()");
        await send('Input.insertText', { text: value });
    };
    const asked = () => waitFor("shown('case-registration-change-dialog')");
    // The saves and lookups in the order they were sent.
    const vehicleTrace = () => evaluate("trace.filter(function (entry) { return entry.save || entry.lookup !== undefined; }).map(function (entry) {"
        + " return entry.save ? 'save ' + entry.registration + (entry.confirmed ? ' confirmed' : '') : 'lookup ' + entry.lookup; })");
    const lookupsAre = count => waitFor(`trace.filter(function (entry) { return entry.lookup !== undefined; }).length === ${count}`);

    await scenario('A new registration, then a mouse press on the lookup: Change registration saves, then looks it up once (2951)', async seen => {
        await typeRegistration('CD34EFG');
        await evaluate('holding.lookup = true');
        await clickOn('#lookup');
        await asked();
        await delay(300);
        seen.asking = await vehicleTrace();
        await clickOn('#change-registration');
        await lookupsAre(1);
        // A second press while the first is in flight.
        await clickOn('#lookup');
        await delay(300);
        await evaluate("release('lookup')");
        await delay(900);
        seen.changed = await vehicleTrace();
        seen.make = await evaluate("document.getElementById('edit-make').value");

        assert.deepEqual(seen.asking, [], 'Nothing is sent before the answer');
        assert.deepEqual(seen.changed, ['save CD34EFG confirmed', 'lookup CD34EFG']);
        assert.equal(seen.make, '', "The previous vehicle's make is gone from the page");
        return seen;
    });

    await scenario('The same press, then Cancel: nothing is sent, the box holds the saved registration and the lookup is idle (2951)', async seen => {
        await typeRegistration('CD34EFG');
        await clickOn('#lookup');
        await asked();
        await clickOn('#keep-registration');
        await delay(900);
        seen.cancelled = await vehicleTrace();
        seen.box = await evaluate("document.getElementById('edit-registration').value");
        await clickOn('#lookup');
        await lookupsAre(1);
        await delay(300);
        seen.later = await vehicleTrace();

        assert.deepEqual(seen.cancelled, []);
        assert.equal(seen.box, 'AB12CDE');
        assert.deepEqual(seen.later, ['lookup AB12CDE'], 'A later press looks up the saved registration');
        return seen;
    });

    await scenario('A double click on the lookup leaves the question open and the typed registration in its box (2991)', async seen => {
        await typeRegistration('CD34EFG');
        const spot = await spotOf('#lookup');
        await clickOn('#lookup');
        await asked();
        seen.under = await evaluate(`document.elementFromPoint(${spot.x}, ${spot.y}).id`);
        await mouseAt('mousePressed', spot, 2); await delay(60); await mouseAt('mouseReleased', spot, 2);
        await delay(600);
        seen.open = await evaluate("shown('case-registration-change-dialog')");
        seen.box = await evaluate("document.getElementById('edit-registration').value");
        seen.sent = await vehicleTrace();

        assert.equal(seen.under, 'case-registration-change-dialog', 'The second press lands on the backdrop');
        assert.equal(seen.open, true);
        assert.equal(seen.box, 'CD34EFG');
        assert.deepEqual(seen.sent, []);
        return seen;
    });

    await scenario('The same press let go away from the lookup is no press (2951)', async seen => {
        await typeRegistration('CD34EFG');
        const spot = await spotOf('#lookup');
        await mouseAt('mousePressed', spot);
        await asked();
        const away = { x: spot.x, y: spot.y + 200 };
        await mouseAt('mouseMoved', away); await mouseAt('mouseReleased', away);
        await clickOn('#change-registration');
        await waitFor('saved().length === 1');
        await delay(900);
        seen.away = await vehicleTrace();

        assert.deepEqual(seen.away, ['save CD34EFG confirmed']);
        return seen;
    });

    await scenario('The lookup by keyboard, and by mouse with the registration unchanged, runs once (2951)', async seen => {
        await typeRegistration('CD34EFG');
        await tab(true);
        await asked();
        await clickOn('#change-registration');
        await waitFor("saved().length === 1 && document.getElementById('edit-registration').defaultValue === 'CD34EFG'");
        await delay(900);
        seen.left = await vehicleTrace();
        await evaluate("document.getElementById('edit-registration').focus()");
        await tab(true);
        seen.focus = await evaluate('focused()');
        await send('Input.dispatchKeyEvent', { type: 'rawKeyDown', key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13 });
        await send('Input.dispatchKeyEvent', { type: 'char', key: 'Enter', text: '\r' });
        await send('Input.dispatchKeyEvent', { type: 'keyUp', key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13 });
        await lookupsAre(1);
        await delay(600);
        seen.keyboard = await vehicleTrace();
        await open('editing=1&section=vehicle&styles=1&registration=1');
        await settled();
        await evaluate("document.getElementById('edit-registration').focus()");
        await clickOn('#lookup');
        await lookupsAre(1);
        await delay(600);
        seen.unchanged = await vehicleTrace();

        assert.deepEqual(seen.left, ['save CD34EFG confirmed'], 'Leaving the box by Tab asks and saves; it is no press');
        assert.equal(seen.focus, 'lookup');
        assert.deepEqual(seen.keyboard, ['save CD34EFG confirmed', 'lookup CD34EFG']);
        assert.deepEqual(seen.unchanged, ['lookup AB12CDE']);
        return seen;
    });

    const openCloseCase = "activate('[data-dialog-open=\"case-close-dialog\"]'); ";

    await scenario('Close case with the e-mail tick is a plain post, and the page it lands on asks for the e-mail dialogue (3120)', async () => {
        await open('close=1');
        await evaluate(openCloseCase + "choose('CollisionEngineersRejected'); press('#close-case')");
        await waitFor("location.search.indexOf('landed=1') >= 0 && window.fixtureReady === true && trace.some(function (e) { return e.mail; })");
        const asked = await evaluate("trace.filter(function (e) { return e.mail; })[0].mail");
        assert.deepEqual(plainPosts.map(post => [post.outcome, post.emailPrincipal]), [['CollisionEngineersRejected', 'true']]);
        assert.ok(asked.includes('/Inbox/abc?') && asked.includes('handler=Dialog'), asked);
        return { posts: plainPosts, asked };
    });

    await scenario('Close case with the e-mail tick cleared, or another outcome, is posted in the background (3120)', async () => {
        await open('close=1');
        const plainBefore = plainPosts.length;
        const posted = () => evaluate("trace.filter(function (e) { return e.close; }).map(function (e) { return e.close; })");
        await evaluate(openCloseCase + "choose('CollisionEngineersRejected'); press('[name=\"emailPrincipal\"]'); mark('#case-close-dialog'); press('#close-case')");
        await waitFor("drawn('#case-close-dialog')");
        await evaluate(openCloseCase + "choose('PrincipalCancelled'); mark('#case-close-dialog'); press('#close-case')");
        await waitFor("drawn('#case-close-dialog')");
        assert.deepEqual(await posted(), ['CollisionEngineersRejected', 'PrincipalCancelled']);
        assert.equal(plainPosts.length, plainBefore, 'Neither is a plain post');
        return posted();
    });

    await scenario('No browser runtime exception', async () => { assert.deepEqual(errors, []); });
} finally {
    await writeFile(join(output, 'evidence.json'), JSON.stringify({ failures, evidence, errors }, null, 2));
    try { ws?.close(); } catch { /* Closed. */ }
    proc.kill();
    server.close();
}
console.log(failures ? `${failures} scenario(s) failed.` : 'Every scenario passed.', 'Evidence:', join(output, 'evidence.json'));
process.exit(failures ? 1 : 0);
