/* Progressive enhancement for /WhatsApp and Case Files -> WhatsApp tab (v58 Stage 2).
   Dialog focus containment, inert background, Escape precedence and details[data-menu]
   are owned by site.js. */
(function () {
  'use strict';

  // Remembers the last loaded Case WhatsApp tab URL per Case across Files redraws (Link/Unlink/catch-up).
  const lastTabUrlByCase = new Map();
  let selectModeExplicit = false;
  let activeFileUnits = [];

  function parseJsonAttr(value) {
    if (!value) return null;
    try { return JSON.parse(value); } catch (_) { return null; }
  }

  function fillSelectedInputs(ids) {
    document.querySelectorAll('[data-wa-selected-inputs]').forEach((host) => {
      host.innerHTML = '';
      ids.forEach((id) => {
        const inp = document.createElement('input');
        inp.type = 'hidden';
        inp.name = 'messageIds';
        inp.value = id;
        host.appendChild(inp);
      });
    });
  }

  function renderFileModalForCase(caseId) {
    const dialog = document.getElementById('wa-file-case-dialog');
    if (!dialog) return;
    const summary = dialog.querySelector('[data-wa-file-summary]');
    const inputsHost = dialog.querySelector('[data-wa-file-inputs]');
    const submitBtn = dialog.querySelector('[data-wa-file-submit]');

    const selectedUnits = activeFileUnits.length;
    let readyUnits = 0;
    let readyFiles = 0;
    const unready = [];
    const targetMsgIds = [];

    activeFileUnits.forEach((unit) => {
      if (!unit || !Array.isArray(unit.files)) return;
      let unitHasReady = false;
      unit.files.forEach((f) => {
        if (!Array.isArray(f.cases) || !f.cases.includes(caseId)) return;
        if (Array.isArray(f.filedCases) && f.filedCases.includes(caseId)) return;
        targetMsgIds.push(f.id);
        if (f.kept) {
          unitHasReady = true;
          readyFiles++;
        } else if (f.unreadyReason) {
          unready.push(`${f.name} (${f.unreadyReason})`);
        }
      });
      if (unitHasReady) readyUnits++;
    });

    if (inputsHost) {
      inputsHost.innerHTML = '';
      Array.from(new Set(targetMsgIds)).forEach((id) => {
        const inp = document.createElement('input');
        inp.type = 'hidden';
        inp.name = 'messageIds';
        inp.value = id;
        inputsHost.appendChild(inp);
      });
    }

    if (summary) {
      summary.innerHTML = '';
      const strong = document.createElement('strong');
      if (readyUnits > 0) {
        const tpl = selectedUnits === 1
          ? (summary.dataset.waModalOne || '')
          : (summary.dataset.waModalMany || '');
        strong.textContent = tpl
          .replace('{ready}', String(readyUnits))
          .replace('{selected}', String(selectedUnits))
          .replace('{files}', String(readyFiles))
          .replace('{fileWord}', readyFiles === 1 ? 'file' : 'files');
      } else {
        strong.textContent = summary.dataset.waModalNone || '';
      }
      summary.appendChild(strong);
      if (unready.length > 0) {
        const sub = document.createElement('span');
        sub.className = 'wa-dialog-summary-sub';
        sub.textContent = `Not ready: ${unready.join(', ')}.`;
        summary.appendChild(sub);
      }
    }

    if (submitBtn) {
      submitBtn.disabled = !caseId || readyFiles === 0;
    }
  }

  function populateFileDialog(units) {
    const dialog = document.getElementById('wa-file-case-dialog');
    if (!dialog) return;
    activeFileUnits = units;
    const select = dialog.querySelector('[data-wa-file-case-select]');
    const caseMap = new Map();
    activeFileUnits.forEach((u) => {
      (u?.cases || []).forEach((c) => {
        if (c && c.id && !caseMap.has(c.id)) caseMap.set(c.id, c.label || c.ref || c.id);
      });
    });

    if (select) {
      select.innerHTML = '';
      caseMap.forEach((ref, id) => {
        const opt = document.createElement('option');
        opt.value = id;
        opt.textContent = ref;
        select.appendChild(opt);
      });
      // Prefer the first linked Case that has an unfiled ready file.
      let defaultId = select.options.length > 0 ? select.options[0].value : '';
      for (const [id] of caseMap) {
        const hasReady = activeFileUnits.some((u) =>
          (u?.files || []).some((f) =>
            (f.cases || []).includes(id) && f.kept && !(f.filedCases || []).includes(id)));
        if (hasReady) {
          defaultId = id;
          break;
        }
      }
      if (defaultId) select.value = defaultId;
      renderFileModalForCase(select.value);
    }
  }

  function populateCaseSelect(select, cases) {
    if (!select) return;
    select.innerHTML = '';
    (cases || []).forEach((c) => {
      if (!c || !c.id) return;
      const opt = document.createElement('option');
      opt.value = c.id;
      opt.textContent = c.label || c.ref || c.id;
      select.appendChild(opt);
    });
  }

  function renderDialogSummary(host, heading, snippet) {
    if (!host) return;
    host.innerHTML = '';
    const strong = document.createElement('strong');
    strong.textContent = heading;
    host.appendChild(strong);
    if (snippet) {
      const sub = document.createElement('span');
      sub.className = 'wa-dialog-summary-sub';
      sub.textContent = snippet;
      host.appendChild(sub);
    }
  }

  function collectSelectedIds() {
    const ids = [];
    document.querySelectorAll('[data-wa-msg-tick]:checked').forEach((cb) => {
      const album = cb.dataset.waAlbumIds;
      if (album) {
        album.split(',').forEach((id) => {
          const trimmed = id.trim();
          if (trimmed) ids.push(trimmed);
        });
      } else if (cb.dataset.waMsgTick) {
        ids.push(cb.dataset.waMsgTick);
      }
    });
    return ids;
  }

  function updateSelectionUi() {
    const pane = document.querySelector('[data-wa-thread-pane]');
    const bar = document.querySelector('[data-wa-bulk-bar]');
    const toggle = document.querySelector('[data-wa-select-toggle]');
    const checkedBoxes = Array.from(document.querySelectorAll('[data-wa-msg-tick]:checked'));

    document.querySelectorAll('[data-wa-msg-tick]').forEach((cb) => {
      const row = cb.closest('.wa-msg');
      if (row) row.classList.toggle('is-checked', cb.checked);
    });

    const selectedCount = checkedBoxes.length;
    const selectedIds = collectSelectedIds();
    const active = selectModeExplicit || selectedCount > 0;

    if (pane) pane.classList.toggle('is-selecting', active);
    if (toggle) toggle.setAttribute('aria-pressed', active ? 'true' : 'false');

    if (bar) {
      bar.hidden = !active;
      const countEl = bar.querySelector('[data-wa-selected-count]');
      if (countEl) {
        countEl.textContent = selectedCount === 0
          ? (countEl.dataset.waEmptyHint || '')
          : `${selectedCount} selected`;
      }
      const linkBtn = bar.querySelector('[data-wa-prepare-link]');
      if (linkBtn) {
        linkBtn.disabled = selectedIds.length === 0;
      }
      const fileBtn = bar.querySelector('[data-wa-prepare-file]');
      if (fileBtn) {
        const anyLinkedMedia = checkedBoxes.some((cb) => !!cb.dataset.waFileMeta);
        fileBtn.disabled = selectedIds.length === 0 || !anyLinkedMedia;
      }
      bar.querySelectorAll('[data-wa-bulk-mark]').forEach((btn) => {
        btn.disabled = selectedIds.length === 0;
      });
      bar.querySelectorAll('[data-wa-bulk-send]').forEach((btn) => {
        btn.disabled = selectedIds.length === 0;
      });
      const readyEl = bar.querySelector('[data-wa-ready-count]');
      if (readyEl) {
        const readyCount = checkedBoxes.filter((cb) => cb.dataset.waMsgReady === 'true').length;
        if (readyCount > 0) {
          const template = selectedCount === 1
            ? (readyEl.dataset.waReadyOne || '')
            : (readyEl.dataset.waReadyMany || '');
          readyEl.textContent = template
            .replace('{ready}', String(readyCount))
            .replace('{selected}', String(selectedCount));
        } else {
          readyEl.textContent = readyEl.dataset.waReadyNone || '';
        }
      }
    }
  }

  function scrollThreadToLatest(root) {
    const stream = (root || document).querySelector('[data-wa-thread-stream]');
    if (stream) {
      stream.scrollTop = stream.scrollHeight;
    }
  }

  function buildFormUrl(form) {
    const url = new URL(form.getAttribute('action') || window.location.href, window.location.href);
    for (const [key, value] of new FormData(form).entries()) {
      if (typeof value === 'string') {
        url.searchParams.set(key, value);
      }
    }
    return url.toString();
  }

  // Registration suggestions use the whole burst window. On Unidentified
  // show the corresponding rows only for the page of messages on screen.
  function showVisibleRegistrations(container) {
    const panel = container.closest('.intake-record [data-file-tab-panel="correspondence"]');
    const table = panel && panel.querySelector('[data-unidentified-chat-messages]');
    if (!table) return;
    const visible = new Set(Array.from(container.querySelectorAll('[data-case-wa-msg]'),
      (row) => row.dataset.caseWaMsg));
    let any = false;
    table.querySelectorAll('[data-unidentified-chat-message]').forEach((row) => {
      row.hidden = !visible.has(row.dataset.unidentifiedChatMessage);
      if (!row.hidden) any = true;
    });
    table.hidden = !any;
  }

  function loadCaseWhatsApp(container, url) {
    if (!container || !url) return;
    const caseKey = container.dataset.caseWhatsappId || '';
    if (caseKey) lastTabUrlByCase.set(caseKey, url);
    const seq = (Number(container.dataset.waSeq) || 0) + 1;
    container.dataset.waSeq = String(seq);
    container.dataset.waLoaded = 'loading';
    // Without script the whole registration table remains readable. Once
    // mounted, show only rows for a message page actually on screen.
    showVisibleRegistrations(container);
    const leaseInput = document.querySelector('#case-edit-form [name="editLeaseToken"]');
    const headers = { 'X-Requested-With': 'fetch' };
    if (leaseInput && leaseInput.value) {
      headers['X-Pegasus-Edit-Lease'] = leaseInput.value;
    }
    fetch(url, { headers })
      .then((res) => {
        if (!res.ok) throw new Error('Load failed');
        return res.text();
      })
      .then((html) => {
        if (Number(container.dataset.waSeq) !== seq) return;
        container.innerHTML = html;
        showVisibleRegistrations(container);
        container.dataset.waLoaded = 'true';
        // Re-run shared mount binders so [data-evidence-item] binds to _EvidenceViewer.
        (window.pegasusMountBinders || []).forEach((binder) => {
          try { binder(container); } catch (_) { /* ignore */ }
        });
      })
      .catch(() => {
        if (Number(container.dataset.waSeq) !== seq) return;
        container.dataset.waLoaded = 'error';
        container.innerHTML = '<p class="empty-line">WhatsApp messages could not be loaded.</p>';
        showVisibleRegistrations(container);
      });
  }

  function ensureActiveCaseTabLoaded(root) {
    const scope = root || document;
    const host = scope.querySelector ? scope.querySelector('[data-case-whatsapp-host]') : null;
    if (!host) return;
    const panel = host.closest('[data-file-tab-panel="whatsapp"], .intake-record [data-file-tab-panel="correspondence"]');
    const isActive = panel && !panel.hidden;
    if (isActive && host.dataset.waLoaded !== 'true' && host.dataset.waLoaded !== 'loading') {
      const caseKey = host.dataset.caseWhatsappId || '';
      const url = (caseKey && lastTabUrlByCase.get(caseKey)) || host.dataset.caseWhatsappUrl;
      loadCaseWhatsApp(host, url);
    }
  }

  function bindWhatsApp(root) {
    scrollThreadToLatest(root);
    ensureActiveCaseTabLoaded(root);
    updateSelectionUi();
  }

  (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bindWhatsApp);
  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', () => bindWhatsApp(document));
  } else {
    bindWhatsApp(document);
  }

  window.addEventListener('hashchange', () => ensureActiveCaseTabLoaded(document));

  document.addEventListener('change', (e) => {
    const t = e.target;
    if (t.matches('[data-wa-auto-submit]') && t.form) {
      t.form.submit();
      return;
    }
    if (t.matches('[data-wa-msg-tick]')) {
      updateSelectionUi();
      return;
    }
    if (t.matches('[data-wa-file-case-select]')) {
      renderFileModalForCase(t.value);
      return;
    }
    if (t.matches('[data-case-wa-feed-select]') || t.matches('[data-case-wa-filter-select]')) {
      const form = t.closest('[data-case-wa-contact-form]');
      const host = t.closest('[data-case-whatsapp-host]');
      if (form && host) {
        loadCaseWhatsApp(host, buildFormUrl(form));
      }
    }
  });

  document.addEventListener('submit', (e) => {
    const form = e.target;
    if (form.matches('[data-case-wa-contact-form]')) {
      e.preventDefault();
      const host = form.closest('[data-case-whatsapp-host]');
      if (host) {
        loadCaseWhatsApp(host, buildFormUrl(form));
      }
    }
  });

  document.addEventListener('click', (e) => {
    const t = e.target;

    if (t.closest('[data-wa-select-toggle]')) {
      selectModeExplicit = !selectModeExplicit;
      if (!selectModeExplicit) {
        document.querySelectorAll('[data-wa-msg-tick]:checked').forEach((cb) => { cb.checked = false; });
        document.querySelectorAll('[data-wa-bulk-bar] [name="fileReadyMedia"]:checked').forEach((cb) => { cb.checked = false; });
      }
      updateSelectionUi();
      return;
    }

    if (t.closest('[data-wa-prepare-link]')) {
      // Every host is filled: the WhatsApp page's Link to Case dialog, and a
      // Case tab's bulk bar, whose own submit button carries the attribute and
      // so posts once the ids are in.
      const ids = collectSelectedIds();
      document.querySelectorAll('[data-wa-selected-inputs]').forEach((host) => {
        host.innerHTML = '';
        ids.forEach((id) => {
          const inp = document.createElement('input');
          inp.type = 'hidden';
          inp.name = 'messageIds';
          inp.value = id;
          host.appendChild(inp);
        });
      });
      return;
    }

    if (t.closest('[data-wa-bulk-mark]')) {
      fillSelectedInputs(collectSelectedIds());
      return;
    }

    if (t.closest('[data-wa-bulk-send]')) {
      fillSelectedInputs(collectSelectedIds());
      return;
    }

    if (t.closest('[data-wa-prepare-file]')) {
      const units = Array.from(document.querySelectorAll('[data-wa-msg-tick]:checked'))
        .map((cb) => parseJsonAttr(cb.dataset.waFileMeta));
      populateFileDialog(units);
      return;
    }

    const msgFileBtn = t.closest('[data-wa-msg-file]');
    if (msgFileBtn) {
      const meta = parseJsonAttr(msgFileBtn.dataset.waFileMeta);
      populateFileDialog(meta ? [meta] : []);
      return;
    }

    const chaseBtn = t.closest('[data-wa-chase-open]');
    if (chaseBtn) {
      const dialog = document.getElementById('wa-chase-dialog');
      if (dialog) {
        dialog.querySelector('[data-wa-action-failure]')?.remove();
        const idInput = dialog.querySelector('[data-wa-chase-msg-id]');
        const casesSelect = dialog.querySelector('[data-wa-chase-cases]');
        const recipientInput = dialog.querySelector('[data-wa-chase-recipient]');
        const outcomeInput = dialog.querySelector('[data-wa-chase-outcome]');
        const contentInput = dialog.querySelector('[data-wa-chase-content]');
        const summary = dialog.querySelector('[data-wa-chase-summary]');
        if (idInput) idInput.value = chaseBtn.dataset.waMsgId || '';
        populateCaseSelect(casesSelect, parseJsonAttr(chaseBtn.dataset.waCases));
        if (recipientInput) recipientInput.value = chaseBtn.dataset.waChatName || '';
        if (outcomeInput) outcomeInput.value = '';
        if (contentInput) contentInput.value = '';
        renderDialogSummary(
          summary,
          `Outbound message · ${chaseBtn.dataset.waMsgTime || ''}`,
          chaseBtn.dataset.waMsgSnippet || '');
      }
      return;
    }

    const queryBtn = t.closest('[data-wa-query-open]');
    if (queryBtn) {
      const dialog = document.getElementById('wa-query-dialog');
      if (dialog) {
        dialog.querySelector('[data-wa-action-failure]')?.remove();
        const idInput = dialog.querySelector('[data-wa-query-msg-id]');
        const casesSelect = dialog.querySelector('[data-wa-query-cases]');
        const categorySelect = dialog.querySelector('[data-wa-query-category]');
        const detailsInput = dialog.querySelector('[data-wa-query-details]');
        const summary = dialog.querySelector('[data-wa-query-summary]');
        if (idInput) idInput.value = queryBtn.dataset.waMsgId || '';
        populateCaseSelect(casesSelect, parseJsonAttr(queryBtn.dataset.waCases));
        if (categorySelect) categorySelect.value = '';
        if (detailsInput) detailsInput.value = '';
        renderDialogSummary(
          summary,
          `Inbound message from ${queryBtn.dataset.waMsgSender || ''} · ${queryBtn.dataset.waMsgTime || ''}`,
          queryBtn.dataset.waMsgSnippet || '');
      }
      return;
    }

    if (t.closest('[data-wa-clear-selection]')) {
      selectModeExplicit = false;
      document.querySelectorAll('[data-wa-msg-tick]:checked').forEach((cb) => { cb.checked = false; });
      document.querySelectorAll('[data-wa-bulk-bar] [name="fileReadyMedia"]:checked').forEach((cb) => { cb.checked = false; });
      updateSelectionUi();
      return;
    }

    const receiptsBtn = t.closest('[data-wa-receipts-open]');
    if (receiptsBtn) {
      const tbody = document.querySelector('[data-wa-receipts-body]');
      if (tbody) {
        tbody.innerHTML = '';
        try {
          const rows = JSON.parse(receiptsBtn.dataset.waReceipts || '[]');
          rows.forEach((r) => {
            const tr = document.createElement('tr');
            [r.name, r.delivered, r.read, r.played].forEach((val) => {
              const td = document.createElement('td');
              td.textContent = val || '—';
              tr.appendChild(td);
            });
            tbody.appendChild(tr);
          });
        } catch (_) { /* ignore malformed */ }
      }
      return;
    }

    if (t.closest('[data-file-tab="whatsapp"], .intake-record [data-file-tab="correspondence"]')) {
      // site.js un-hides the panel on click; run after it flips hidden.
      queueMicrotask(() => ensureActiveCaseTabLoaded(document));
      return;
    }

    const noteBtn = t.closest('[data-wa-note-open]');
    if (noteBtn) {
      const dialog = document.getElementById('wa-contact-note-dialog');
      if (dialog) {
        const orgInput = dialog.querySelector('[data-wa-note-org-id]');
        const verInput = dialog.querySelector('[data-wa-note-version]');
        const nameEl = dialog.querySelector('[data-wa-note-contact-name]');
        const textInput = dialog.querySelector('[data-wa-note-input]');
        if (orgInput) orgInput.value = noteBtn.dataset.orgId || '';
        if (verInput) verInput.value = noteBtn.dataset.linkVersion || '';
        if (nameEl) nameEl.textContent = noteBtn.dataset.orgName || '';
        if (textInput) textInput.value = noteBtn.dataset.linkNote || '';
      }
      return;
    }

    const modeLink = t.closest('[data-case-wa-load]');
    if (modeLink) {
      e.preventDefault();
      const host = modeLink.closest('[data-case-whatsapp-host]');
      if (host) loadCaseWhatsApp(host, modeLink.getAttribute('href'));
    }
  });

  let contactSearchSeq = 0;
  let contactSearchTimer = null;
  document.addEventListener('input', (e) => {
    const input = e.target;
    if (!input.matches('[data-wa-contact-search]')) return;
    const baseUrl = input.dataset.waContactSearchUrl;
    const select = input.closest('form')?.querySelector('[data-wa-contact-results]');
    if (!baseUrl || !select) return;
    clearTimeout(contactSearchTimer);
    const q = input.value.trim();
    const seq = ++contactSearchSeq;
    if (!q) {
      select.innerHTML = '';
      return;
    }
    contactSearchTimer = setTimeout(() => {
      const url = new URL(baseUrl, window.location.href);
      url.searchParams.set('q', q);
      fetch(url.toString(), { headers: { 'X-Requested-With': 'fetch' } })
        .then((res) => (res.ok ? res.json() : []))
        .then((items) => {
          if (seq !== contactSearchSeq) return;
          select.innerHTML = '';
          (items || []).forEach((item) => {
            const opt = document.createElement('option');
            opt.value = item.id;
            opt.dataset.linkVersion = item.version != null ? String(item.version) : '';
            opt.dataset.contactRole = item.role || '';
            opt.textContent = item.role ? `${item.name} · ${item.role}` : item.name;
            select.appendChild(opt);
          });
          syncSelectedContactMeta(select);
        })
        .catch(() => { /* ignore */ });
    }, 180);
  });

  function syncSelectedContactMeta(select) {
    const form = select?.closest('form');
    if (!form) return;
    const opt = select.options[select.selectedIndex];
    const verInput = form.querySelector('[data-wa-link-contact-version]');
    const roleInput = form.querySelector('[data-wa-link-contact-role]');
    if (verInput) verInput.value = opt?.dataset?.linkVersion || '';
    if (roleInput) roleInput.value = opt?.dataset?.contactRole || '';
  }

  document.addEventListener('change', (e) => {
    if (e.target.matches('[data-wa-contact-results]')) {
      syncSelectedContactMeta(e.target);
    }
  });
})();
