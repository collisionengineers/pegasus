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

    // The repair spec's Target % of value sum on the chosen retail:
    // RepairSpecificationScaling.TargetGross (value x percent / 100), rounded
    // to the penny and shown as RepairSpecificationWording.Money shows it. A
    // percentage outside 1 to 100 gives no figure.
    function calculate() {
        var row = form.querySelector('tr.selected');
        var basis = row ? parseFloat(row.getAttribute('data-retail')) : NaN;
        var percent = parseFloat(target.value);
        var absent = calculator.getAttribute('data-absent');
        say(calculator.querySelector('[data-tools-basis-value]'), basis > 0 ? money(basis) : absent, !(basis > 0));
        calculator.querySelector('[data-tools-basis-name]').textContent =
            basis > 0 ? row.getAttribute('data-basis-name') : calculator.getAttribute('data-no-basis');
        var known = basis > 0 && percent >= 1 && percent <= 100;
        say(calculator.querySelector('[data-tools-target-cost]'), known ? money(Math.round(basis * percent) / 100) : absent, !known);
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
    mileage.addEventListener('input', offer);
    target.addEventListener('input', calculate);
    offer();
    calculate();
}());
