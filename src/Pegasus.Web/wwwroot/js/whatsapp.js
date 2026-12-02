/* Progressive enhancement for /WhatsApp and Case Files -> WhatsApp tab (v56 Stage 2).
   Dialog focus containment, inert background and Escape precedence are owned by site.js ([data-dialog]). */
(function () {
  'use strict';

  // Remembers the last loaded Case WhatsApp tab URL per Case across Files redraws (Link/Unlink/catch-up).
  const lastTabUrlByCase = new Map();

  function updateBulkBar() {
    const bar = document.querySelector('[data-wa-bulk-bar]');
    if (!bar) return;
    const checked = Array.from(document.querySelectorAll('[data-wa-msg-tick]:checked'));
    bar.hidden = checked.length === 0;
    const countEl = bar.querySelector('[data-wa-selected-count]');
    if (countEl) countEl.textContent = `${checked.length} selected`;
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
    fetch(url, { headers: { 'X-Requested-With': 'fetch' } })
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
      updateBulkBar();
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

    if (t.closest('[data-wa-prepare-link]')) {
      const checked = Array.from(document.querySelectorAll('[data-wa-msg-tick]:checked'));
      const host = document.querySelector('[data-wa-selected-inputs]');
      if (host) {
        host.innerHTML = '';
        checked.forEach((cb) => {
          const inp = document.createElement('input');
          inp.type = 'hidden';
          inp.name = 'messageIds';
          inp.value = cb.dataset.waMsgTick;
          host.appendChild(inp);
        });
      }
      return;
    }

    if (t.closest('[data-wa-clear-selection]')) {
      document.querySelectorAll('[data-wa-msg-tick]:checked').forEach((cb) => { cb.checked = false; });
      updateBulkBar();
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

    const modeLink = t.closest('[data-case-wa-load]');
    if (modeLink) {
      e.preventDefault();
      const host = modeLink.closest('[data-case-whatsapp-host]');
      if (host) loadCaseWhatsApp(host, modeLink.getAttribute('href'));
    }
  });
})();
