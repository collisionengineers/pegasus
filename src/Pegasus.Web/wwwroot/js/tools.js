// The Tools page. The Experian check and each valuation are posted with fetch
// and answered in place, so one charged answer does not redraw away another;
// the chosen valuation row is the percentage calculator's basis.
(function () {
    'use strict';
    var page = document.querySelector('.tools-page');
    if (!page) {
        return;
    }
    var busy = window.pegasusBusy;

    function post(form, submitter) {
        var body = new FormData(form);
        if (submitter && submitter.name) {
            body.append(submitter.name, submitter.value);
        }
        return fetch(form.getAttribute('action'), {
            method: 'POST',
            body: body,
            credentials: 'same-origin',
            headers: { 'X-Requested-With': 'fetch', 'Accept': 'application/json' }
        }).then(function (response) {
            if (!response.ok) {
                throw new Error(String(response.status));
            }
            return response.json();
        });
    }

    function money(value) {
        return '£' + value.toLocaleString('en-GB', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
    }

    function say(box, text, empty) {
        box.textContent = text;
        box.classList.toggle('empty', empty);
    }

    var lookup = page.querySelector('[data-tools-lookup]');
    if (lookup) {
        lookup.addEventListener('submit', function () {
            busy.start(lookup.querySelector('button[type="submit"]'), lookup);
        });
    }

    var historyForm = page.querySelector('[data-tools-history-form]');
    if (historyForm) {
        historyForm.addEventListener('submit', function (event) {
            event.preventDefault();
            var button = historyForm.querySelector('button[type="submit"]');
            if (button.hasAttribute('data-busy')) {
                return;
            }
            var section = historyForm.closest('[data-tools-history]');
            var noData = section.querySelector('[data-tools-history-nodata]');
            var unavailable = section.querySelector('[data-tools-history-unavailable]');
            noData.hidden = true;
            unavailable.hidden = true;
            var body = post(historyForm);
            busy.start(button);
            body.then(function (answer) {
                noData.hidden = answer.status !== 'no_data';
                unavailable.hidden = answer.status !== 'unavailable';
                if (answer.status === 'ok') {
                    say(section.querySelector('[data-tools-history-text]'), answer.text, false);
                    preselectPreviousTotalLoss(answer.previousTotalLoss === true);
                }
            }).catch(function () {
                unavailable.hidden = false;
            }).then(function () {
                // Ending the form, not only the button, lets it be pressed again.
                busy.end(historyForm);
            });
        });
    }

    var form = page.querySelector('[data-tools-valuation-form]');
    var calculator = page.querySelector('[data-tools-calculator]');
    if (!form || !calculator) {
        return;
    }
    var rows = Array.prototype.slice.call(form.querySelectorAll('[data-tools-source]'));
    var mileage = form.querySelector('[name="mileage"]');
    var target = calculator.querySelector('[data-tools-target]');
    var ptl = page.querySelector('[data-tools-ptl]');
    var ptlToggle = ptl.querySelector('[data-tools-ptl-toggle]');
    var ptlChoices = Array.prototype.slice.call(ptl.querySelectorAll('[data-tools-ptl-choice]'));
    var ptlTouched = false;

    function ptlChoice() {
        var picked = ptlChoices.filter(function (radio) { return radio.checked; })[0];
        return ptlToggle.checked && picked ? picked.value : null;
    }

    // As the Case's control: ticking starts at the preselected percentage,
    // unticking clears it, and the percentages wait for the tick.
    function paintPreviousTotalLoss() {
        if (ptlToggle.checked && !ptlChoices.some(function (radio) { return radio.checked; })) {
            ptlChoices.forEach(function (radio) {
                radio.checked = radio.value === ptl.getAttribute('data-preselect');
            });
        }
        ptlChoices.forEach(function (radio) {
            radio.disabled = !ptlToggle.checked;
            radio.checked = radio.checked && ptlToggle.checked;
        });
    }

    // As the Case opens the choice from the check: ticked on a write-off and
    // unticked with none, until staff set it.
    function preselectPreviousTotalLoss(writeOffFound) {
        if (!ptlTouched) {
            ptlToggle.checked = writeOffFound;
            paintPreviousTotalLoss();
            calculate();
        }
    }

    // The figure a row carries for the previous total loss chosen.
    function figure(row, name) {
        return row ? parseFloat(row.getAttribute(name)) : NaN;
    }

    function put(selector, value) {
        var known = value !== null;
        say(calculator.querySelector(selector), known ? money(value) : calculator.getAttribute('data-absent'), !known);
    }

    // Core works out the Engineer's Value and the previous total loss
    // (ValuationCalculationPolicy.Calculate) and each row carries them. The
    // two sums here are the repair spec's Target % of value,
    // RepairSpecificationScaling.TargetGross (value x percent / 100) to the
    // penny, and its figure without VAT, inc / (1 + DefaultVatPercent / 100)
    // to the penny, the split UlaInvoiceProjection makes of a sum inc VAT.
    // A percentage outside 1 to 100 gives no figure.
    function calculate() {
        var row = form.querySelector('tr.selected');
        var basis = row ? parseFloat(row.getAttribute('data-retail')) : NaN;
        var choice = ptlChoice();
        var value = figure(row, choice ? 'data-value-' + choice : 'data-value-none');
        var taken = choice ? figure(row, 'data-ptl-' + choice) : NaN;
        var percent = parseFloat(target.value);
        var known = value > 0 && percent >= 1 && percent <= 100;
        var incPence = known ? Math.round(value * percent) : 0;
        var vat = parseFloat(calculator.getAttribute('data-vat-percent'));
        put('[data-tools-basis-value]', basis > 0 ? basis : null);
        calculator.querySelector('[data-tools-basis-name]').textContent =
            basis > 0 ? row.getAttribute('data-basis-name') : calculator.getAttribute('data-no-basis');
        calculator.querySelector('[data-tools-ptl-read]').textContent =
            choice ? '−' + choice + ' %' : calculator.getAttribute('data-no-loss');
        ptl.querySelector('[data-tools-ptl-amount]').textContent = taken >= 0 ? '− ' + money(taken) : '';
        put('[data-tools-engineer-value]', value >= 0 ? value : null);
        put('[data-tools-target-cost]', known ? incPence / 100 : null);
        put('[data-tools-target-cost-ex]', known ? Math.round(incPence / (1 + vat / 100)) / 100 : null);
    }

    function choose(chosen) {
        rows.forEach(function (row) {
            var on = row === chosen;
            row.classList.toggle('selected', on);
            if (on) {
                row.setAttribute('aria-selected', 'true');
            } else {
                row.removeAttribute('aria-selected');
            }
            row.querySelector('[data-tools-basis]').checked = on;
            row.querySelector('[data-tools-chosen]').hidden = !on;
        });
        calculate();
    }

    // A row shows its figures, or one of the two sentences in their place.
    function show(row, answer) {
        var valued = answer.status === 'ok';
        row.querySelectorAll('[data-tools-figure]').forEach(function (cell) {
            cell.hidden = !valued;
        });
        row.querySelector('[data-tools-said]').hidden = valued;
        row.querySelector('[data-tools-pick]').hidden = !valued;
        if (valued) {
            row.setAttribute('data-retail', answer.retail);
            ['none', '10', '20'].forEach(function (key) {
                row.setAttribute('data-value-' + key, (answer.values || {})[key] || '');
                if (key !== 'none') {
                    row.setAttribute('data-ptl-' + key, (answer.ptl || {})[key] || '');
                }
            });
            row.querySelector('input[type="month"]').value = answer.guideMonth;
            row.querySelector('[data-tools-retail]').textContent = money(Number(answer.retail));
            row.querySelector('[data-tools-trade]').textContent = money(Number(answer.trade));
            choose(row);
            return;
        }
        var notValued = row.querySelector('[data-tools-not-valued]');
        notValued.textContent = answer.message || '';
        notValued.hidden = answer.status !== 'not_valued';
        row.querySelector('[data-tools-unavailable]').hidden = answer.status === 'not_valued';
        row.removeAttribute('data-retail');
        if (row.classList.contains('selected')) {
            choose(null);
        }
    }

    form.addEventListener('submit', function (event) {
        event.preventDefault();
        var button = event.submitter;
        if (!button || button.hasAttribute('data-busy')) {
            return;
        }
        var row = button.closest('[data-tools-source]');
        var body = post(form, button);
        var done = false;
        busy.start(button);
        body.then(function (answer) {
            done = answer.status === 'ok';
            show(row, answer);
        }).catch(function () {
            show(row, { status: 'unavailable' });
        }).then(function () {
            busy.end(button, { done: done });
            offer();
        });
    });

    form.addEventListener('click', function (event) {
        var row = event.target.closest('[data-tools-source]');
        if (row && row.getAttribute('data-retail') && !event.target.closest('button, input, label')) {
            choose(row);
        }
    });
    form.addEventListener('change', function (event) {
        if (event.target.matches('[data-tools-basis]')) {
            choose(event.target.closest('[data-tools-source]'));
        }
    });

    // Get valuation asks at the box's figure, so without one it is not offered.
    // A button still waiting for its answer stays where it is.
    function offer() {
        var none = mileage.value === '' || !mileage.validity.valid;
        form.querySelectorAll('[data-tools-value]').forEach(function (button) {
            button.hidden = none && !button.hasAttribute('data-busy');
        });
    }
    ptl.addEventListener('change', function () {
        ptlTouched = true;
        paintPreviousTotalLoss();
        calculate();
    });
    mileage.addEventListener('input', offer);
    target.addEventListener('input', calculate);
    offer();
    paintPreviousTotalLoss();
    calculate();
}());
