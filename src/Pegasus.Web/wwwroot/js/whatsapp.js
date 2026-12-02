/* Progressive enhancement for /WhatsApp and Case Files -> WhatsApp tab (v56 Stage 2). */
(function () {
  'use strict';

  let lastFocused = null;
  let backdropTarget = null;

  function openDialog(id) {
    const dlg = document.getElementById(id);
    if (!dlg) return;
    lastFocused = document.activeElement;
    dlg.hidden = false;
    const focusEl = dlg.querySelector('h2[tabindex], input:not([type="hidden"]), button');
    if (focusEl && typeof focusEl.focus === 'function') focusEl.focus();
  }

  function closeDialogs() {
    document.querySelectorAll('[data-wa-dialog]').forEach((d) => { d.hidden = true; });
    if (lastFocused && typeof lastFocused.focus === 'function') {
      lastFocused.focus();
      lastFocused = null;
    }
  }

  function updateBulkBar() {
    const bar = document.querySelector('[data-wa-bulk-bar]');
    if (!bar) return;
    const checked = Array.from(document.querySelectorAll('[data-wa-msg-tick]:checked'));
    bar.hidden = checked.length === 0;
    const countEl = bar.querySelector('[data-wa-selected-count]');
    if (countEl) countEl.textContent = `${checked.length} selected`;
  }

  function loadCaseWhatsApp(container, url) {
    if (!container || !url) return;
    container.dataset.waLoaded = 'loading';
    fetch(url, { headers: { 'X-Requested-With': 'fetch' } })
      .then((res) => {
        if (!res.ok) throw new Error('Failed to load WhatsApp messages.');
        return res.text();
      })
      .then((html) => {
        container.innerHTML = html;
        container.dataset.waLoaded = 'true';
      })
      .catch(() => {
        container.dataset.waLoaded = 'error';
        container.innerHTML = '<p class="empty-line">WhatsApp messages could not be loaded.</p>';
      });
  }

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
        const params = new URLSearchParams(new FormData(form));
        loadCaseWhatsApp(host, `${form.getAttribute('action')}?${params.toString()}`);
      }
    }
  });

  document.addEventListener('submit', (e) => {
    const form = e.target;
    if (form.matches('[data-case-wa-contact-form]')) {
      e.preventDefault();
      const host = form.closest('[data-case-whatsapp-host]');
      if (host) {
        const params = new URLSearchParams(new FormData(form));
        loadCaseWhatsApp(host, `${form.getAttribute('action')}?${params.toString()}`);
      }
    }
  });

  document.addEventListener('click', (e) => {
    const t = e.target;

    const openBtn = t.closest('[data-wa-open-dialog]');
    if (openBtn) {
      openDialog(openBtn.dataset.waOpenDialog);
      return;
    }

    if (t.closest('[data-wa-open-link-dialog]')) {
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
      openDialog('wa-link-case-dialog');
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
      openDialog('wa-receipts-dialog');
      return;
    }

    if (t.closest('[data-wa-dialog-close]')) {
      closeDialogs();
      return;
    }

    // Lazy-load Case Files -> WhatsApp tab when clicked
    const tabBtn = t.closest('[data-file-tab="whatsapp"]');
    if (tabBtn) {
      const host = document.querySelector('[data-case-whatsapp-host]');
      if (host && host.dataset.waLoaded !== 'true' && host.dataset.waLoaded !== 'loading') {
        loadCaseWhatsApp(host, host.dataset.caseWhatsappUrl);
      }
      return;
    }

    // Switch between Linked to Case and All from contact inside Case tab
    const modeLink = t.closest('[data-case-wa-load]');
    if (modeLink) {
      e.preventDefault();
      const host = modeLink.closest('[data-case-whatsapp-host]');
      if (host) loadCaseWhatsApp(host, modeLink.getAttribute('href'));
    }
  });

  document.addEventListener('pointerdown', (e) => {
    backdropTarget = e.target.matches && e.target.matches('[data-wa-dialog]') ? e.target : null;
  });
  document.addEventListener('click', (e) => {
    if (backdropTarget && e.target === backdropTarget) closeDialogs();
    backdropTarget = null;
  });
  document.addEventListener('keydown', (e) => {
    if (e.key === 'Escape') closeDialogs();
  });
})();
