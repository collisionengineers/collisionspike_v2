/* Progressive enhancement for /WhatsApp and Case Files -> WhatsApp tab (v58 Stage 2).
   Dialog focus containment, inert background, Escape precedence and details[data-menu]
   are owned by site.js. */
(function () {
  'use strict';

  // Remembers the last loaded Case WhatsApp tab URL per Case across Files redraws (Link/Unlink/catch-up).
  const lastTabUrlByCase = new Map();
  let selectModeExplicit = false;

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

    const selectedIds = collectSelectedIds();
    const active = selectModeExplicit || checkedBoxes.length > 0;

    if (pane) pane.classList.toggle('is-selecting', active);
    if (toggle) toggle.setAttribute('aria-pressed', active ? 'true' : 'false');

    if (bar) {
      bar.hidden = !active;
      const countEl = bar.querySelector('[data-wa-selected-count]');
      if (countEl) {
        countEl.textContent = selectedIds.length === 0
          ? (countEl.dataset.waEmptyHint || 'Select messages to link to a Case')
          : `${selectedIds.length} selected`;
      }
      const linkBtn = bar.querySelector('[data-wa-prepare-link]');
      if (linkBtn) {
        linkBtn.disabled = selectedIds.length === 0;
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

  function loadCaseWhatsApp(container, url) {
    if (!container || !url) return;
    const caseKey = container.dataset.caseWhatsappId || '';
    if (caseKey) lastTabUrlByCase.set(caseKey, url);
    const seq = (Number(container.dataset.waSeq) || 0) + 1;
    container.dataset.waSeq = String(seq);
    container.dataset.waLoaded = 'loading';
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
      });
  }

  function ensureActiveCaseTabLoaded(root) {
    const scope = root || document;
    const host = scope.querySelector ? scope.querySelector('[data-case-whatsapp-host]') : null;
    if (!host) return;
    const panel = host.closest('[data-file-tab-panel="whatsapp"]');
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
      }
      updateSelectionUi();
      return;
    }

    if (t.closest('[data-wa-prepare-link]')) {
      const ids = collectSelectedIds();
      const host = document.querySelector('[data-wa-selected-inputs]');
      if (host) {
        host.innerHTML = '';
        ids.forEach((id) => {
          const inp = document.createElement('input');
          inp.type = 'hidden';
          inp.name = 'messageIds';
          inp.value = id;
          host.appendChild(inp);
        });
      }
      return;
    }

    if (t.closest('[data-wa-clear-selection]')) {
      selectModeExplicit = false;
      document.querySelectorAll('[data-wa-msg-tick]:checked').forEach((cb) => { cb.checked = false; });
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

    if (t.closest('[data-file-tab="whatsapp"]')) {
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
