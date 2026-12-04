// Case record behaviour (v26). Everything here is a convenience on top of
// markup that already works as plain forms and links; nothing creates a
// separate mutation path and no business rule lives in the browser.
//
// Blocks, in order:
//   frame       sticky measure, lazy section bodies, the
//               section nav, in-place actions (fetch + swap), the edit
//               session (save as you go, heartbeat, expiry)
//   sections    the section-owned enhancements (damage clicker, valuation
//               calculator, estimate grid, report images, files, viewer)
//
// Every binder is root-scoped and idempotent so a body mounted later (a lazy
// section, an in-place swap) joins the same behaviour.

// --- frame ------------------------------------------------------------------
(function () {
    'use strict';

    var record = document.querySelector('[data-case-record]');
    if (!record) {
        return;
    }

    var block = record.querySelector('[data-sticky-block]');
    var nav = record.querySelector('[data-section-nav]');
    var main = document.getElementById('case-main');
    var activeKey = record.getAttribute('data-section-current') || 'overview';
    var fragmentPath = window.location.pathname.replace(/\/+$/, '') + '/Section';
    var submitting = false;
    // Save as you go (operator, 29 September 2026): a change to the Case
    // form is committed through the one Save handler as soon as it is made,
    // at once for a simple cell and after a short idle for a composite
    // editor, and the page keeps editing. One commit is in flight at a time;
    // a change made during it commits again when it lands, and whatever
    // waits on the queue (an action, a link away) runs once it is empty.
    var COMMIT_IDLE_MS = 1000;
    var commitTimer = null;
    var commitPending = false;
    var commitInFlight = false;
    var commitWaiters = [];
    var commitStatus = null;
    // System work (custody, a lookup, a filing) moves the Case under the
    // lease without ending it (operator, 6 October 2026); the page catches up
    // with it once nothing is in flight.
    var catchUpWanted = false;
    // A landed save draws the sections that show what it changed (the
    // Engineer's Value in Settlement, a registration in the Report title) by
    // the same catch up, once nothing waits on the queue (operator, 7
    // October 2026).
    var redrawWanted = false;
    // One editor: the record's Save form. The Repair Spec and the valuation
    // calculator are controls of it.
    var editorLabels = {
        'case-edit-form': 'Case'
    };
    var pendingAnchor = null;
    var jumpedKey = null;
    var navigationVersion = 0;

    function links() {
        return Array.prototype.slice.call(nav.querySelectorAll('[data-section-link]'));
    }
    function sections() {
        return Array.prototype.slice.call(main.querySelectorAll('.record-section'));
    }
    function sectionFor(key) {
        return document.getElementById('section-' + key);
    }
    // A host nested under another (Damage and Valuation inside Vehicle, v28
    // P26) has no link of its own: its parent's link speaks for it.
    function ownerKey(key) {
        var host = sectionFor(key);
        return host && host.getAttribute('data-section-parent') ? host.getAttribute('data-section-parent') : key;
    }

    // Keep anchors aligned when the ribbon changes height, including swaps.
    function measure() {
        record.style.setProperty('--sticky-h', block.offsetHeight + 'px');
    }
    function readingLine() {
        return block.getBoundingClientRect().bottom;
    }
    // The reading line once the page has moved and the block has stuck. At
    // the top of the page the block stands lower, under the page's padding
    // and any notice, so a landing worked out from where it stands now would
    // stop that much short.
    function stuckLine() {
        var top = parseFloat(window.getComputedStyle(block).top);
        return isNaN(top) ? readingLine() : Math.min(readingLine(), top + block.offsetHeight);
    }

    function syncTaskWhen(select) {
        var form = select && select.closest('[data-case-task-form]');
        if (!form) { return; }
        var wrap = form.querySelector('[data-task-stage-takeover]');
        if (!wrap) { return; }
        var isStage = (select.value || '').indexOf('stage:') === 0;
        wrap.hidden = !isStage;
        var box = wrap.querySelector('input[type="checkbox"]');
        if (box && !isStage) { box.checked = false; }
    }
    function bindMounted(root) {
        (window.pegasusMountBinders || []).forEach(function (bind) { bind(root); });
        if (root && root.querySelectorAll) {
            root.querySelectorAll('[data-task-when]').forEach(syncTaskWhen);
        }
    }
    document.querySelectorAll('[data-task-when]').forEach(syncTaskWhen);

    // A report blocker names the tab inside its section that clears it
    // (operator, 1 October 2026): Files opens on Images, Report on Fee. The
    // tab's own button is pressed, so the tab binders stay the one owner.
    function openSubTab(host, tab) {
        if (!host || !tab) { return; }
        var button = host.querySelector('[data-file-tab="' + tab + '"], [data-report-tab="' + tab + '"]');
        if (button && button.getAttribute('aria-selected') !== 'true') { button.click(); }
    }

    // ---- lazy bodies --------------------------------------------------------
    function editLeaseToken() {
        var input = document.querySelector('input[name="editLeaseToken"]');
        return input ? input.value : '';
    }
    function mount(placeholder, then) {
        var key = placeholder.getAttribute('data-lazy');
        if (!key) {
            return;
        }
        var waiting = placeholder.pegasusLazyWaiting || (placeholder.pegasusLazyWaiting = []);
        if (then) {
            waiting.push(then);
        }
        var attempted = Number(placeholder.dataset.lazyAttemptedAt || 0);
        if (placeholder.dataset.lazyState === 'loading') {
            return;
        }
        if (placeholder.dataset.lazyState === 'failed' && Date.now() - attempted < 5000) {
            return;
        }
        placeholder.dataset.lazyState = 'loading';
        placeholder.dataset.lazyAttemptedAt = String(Date.now());
        var headers = { 'Accept': 'text/html' };
        var lease = editLeaseToken();
        var requestedMain = main;
        var requestedVersion = record.getAttribute('data-case-version');
        function stillCurrent() {
            return placeholder.isConnected && requestedMain === main && main.contains(placeholder)
                && record.getAttribute('data-case-version') === requestedVersion && editLeaseToken() === lease;
        }
        // The Case moved on under the read (a commit landed first, issue
        // 1497). A placeholder still standing is read again with the Case's
        // authority now, and keeps who waits on it; one a swap replaced has
        // gone, and a jump waiting on it settles on what stands there now.
        function thrownAway() {
            delete placeholder.dataset.lazyState;
            if (placeholder.isConnected && main.contains(placeholder)) {
                mount(placeholder);
                return;
            }
            waiting.length = 0;
            settlePendingAnchor();
            spy();
        }
        if (lease) {
            headers['X-Pegasus-Edit-Lease'] = lease;
        }
        // The Inspection view's bodies read the Inspection's own work (v29).
        var view = record.getAttribute('data-case-view');
        var fragmentUrl = fragmentPath + '?section=' + encodeURIComponent(key)
            + (view ? '&view=' + encodeURIComponent(view) : '');
        fetch(fragmentUrl, { credentials: 'same-origin', headers: headers })
            .then(function (response) {
                if (!response.ok || response.redirected || !(response.headers.get('Content-Type') || '').includes('text/html')) {
                    throw new Error('section ' + key + ': ' + response.status);
                }
                return response.text();
            })
            .then(function (html) {
                if (!stillCurrent()) {
                    thrownAway();
                    return;
                }
                var parsed = document.createElement('div');
                parsed.innerHTML = html;
                var host = parsed.querySelector('.record-section');
                if (!host || host.id !== 'section-' + key || host.getAttribute('data-section') !== key) {
                    throw new Error('section ' + key + ': invalid response');
                }
                placeholder.replaceWith(host);
                // Binders scan below their root, so the mounted section is
                // bound through its parent (every binder is idempotent).
                bindMounted(host.parentElement || host);
                measure();
                waiting.splice(0, waiting.length).forEach(function (callback) { callback(host); });
                settlePendingAnchor();
                spy();
            })
            .catch(function (error) {
                if (!stillCurrent()) {
                    thrownAway();
                    return;
                }
                placeholder.dataset.lazyState = 'failed';
                placeholder.textContent = 'This section could not be loaded.';
                waiting.length = 0;
                settlePendingAnchor();
                spy();
                if (window.console && window.console.error) {
                    window.console.error('Case section failed to load: ' + key, error);
                }
            });
    }
    // ---- Notes: a tab's Newer and Older (v53) ---------------------------
    // The link is an address that works by itself. Here it reads the section
    // from the fragment path and swaps the two tabs alone, so the Case note
    // being typed, the chase dialog and an edit session's unsaved fields all
    // stay. The # part names the tab, so the shell's tab binder opens it and a
    // reload returns to the same page of it. A read that fails follows the link.
    document.addEventListener('click', function (event) {
        var link = event.target instanceof Element ? event.target.closest('#section-notes a[data-notes-page]') : null;
        if (!link || event.defaultPrevented || event.button !== 0
            || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) {
            return;
        }
        var current = link.closest('[data-case-notes-tabs]');
        if (!current || current.dataset.notesPageState === 'loading') {
            if (current) { event.preventDefault(); }
            return;
        }
        event.preventDefault();
        current.dataset.notesPageState = 'loading';
        var address = new URL(link.href, window.location.href);
        var headers = { 'Accept': 'text/html' };
        var lease = editLeaseToken();
        if (lease) {
            headers['X-Pegasus-Edit-Lease'] = lease;
        }
        fetch(fragmentPath + address.search, { credentials: 'same-origin', headers: headers })
            .then(function (response) {
                if (!response.ok || response.redirected || !(response.headers.get('Content-Type') || '').includes('text/html')) {
                    throw new Error('notes page: ' + response.status);
                }
                return response.text();
            })
            .then(function (html) {
                var parsed = document.createElement('div');
                parsed.innerHTML = html;
                var next = parsed.querySelector('#section-notes [data-case-notes-tabs]');
                if (!next || !current.isConnected) {
                    throw new Error('notes page: invalid response');
                }
                if (window.history && window.history.replaceState) {
                    window.history.replaceState(null, '', address.pathname + address.search + address.hash);
                }
                current.replaceWith(next);
                bindMounted(next.parentElement || next);
                measure();
                var top = next.getBoundingClientRect().top;
                var line = stuckLine();
                if (top < line) {
                    window.scrollBy(0, top - line - 8);
                }
                var selected = next.querySelector('[data-file-tab][aria-selected="true"]');
                if (selected) { selected.focus({ preventScroll: true }); }
            })
            .catch(function () {
                window.location.assign(link.href);
            });
    });

    // The Tasks dialog's body is fetched as it opens, as a section's body is
    // as it approaches (operator, 13 October 2026). A page that drew the
    // dialog open (?dialog=tasks) drew its body with it.
    document.addEventListener('click', function (event) {
        var assign = event.target.closest && event.target.closest('[data-assign-query]');
        var assignForm = assign ? document.querySelector('[data-assign-query-form]') : null;
        if (assignForm) {
            var queryId = assignForm.querySelector('[name="queryId"]');
            if (queryId) {
                queryId.value = assign.getAttribute('data-assign-query') || '';
            }
            var select = assignForm.querySelector('[name="assignee"]');
            var current = assign.getAttribute('data-assign-current');
            if (select && current) {
                select.value = current;
            }
        }
        var opener = event.target.closest && event.target.closest('[data-dialog-open="case-tasks-dialog"]');
        var body = opener ? document.querySelector('[data-case-tasks-body][data-lazy-tasks]') : null;
        if (!body || body.dataset.lazyState === 'loading') {
            return;
        }
        body.dataset.lazyState = 'loading';
        var headers = { 'Accept': 'text/html' };
        var lease = editLeaseToken();
        if (lease) {
            headers['X-Pegasus-Edit-Lease'] = lease;
        }
        var view = record.getAttribute('data-case-view');
        fetch(fragmentPath + '?section=tasks' + (view ? '&view=' + encodeURIComponent(view) : ''),
            { credentials: 'same-origin', headers: headers })
            .then(function (response) {
                if (!response.ok || response.redirected) { throw new Error('tasks: ' + response.status); }
                return response.text();
            })
            .then(function (html) {
                var parsed = document.createElement('div');
                parsed.innerHTML = html;
                var next = parsed.querySelector('[data-case-tasks-body]');
                if (!next || next.hasAttribute('data-lazy-tasks')) { throw new Error('tasks: invalid response'); }
                if (!body.isConnected) { return; }
                body.replaceWith(next);
                bindMounted(next);
            })
            .catch(function (error) {
                if (!body.isConnected) { return; }
                body.dataset.lazyState = 'failed';
                body.textContent = 'This section could not be loaded.';
                if (window.console && window.console.error) {
                    window.console.error('Case tasks failed to load', error);
                }
            });
    });
    // A body is read as the reader nears it: within two and a half screens.
    function approaching(placeholder) {
        return placeholder.getBoundingClientRect().top < window.innerHeight * 2.5;
    }
    function mountApproaching() {
        main.querySelectorAll('[data-lazy]').forEach(function (placeholder) {
            if (approaching(placeholder)) {
                mount(placeholder);
            }
        });
    }

    // ---- jumping and the scroll spy ----------------------------------------
    // Where a jump lands, in one scroll made at once: the section under the
    // section row, or lower, with its marked field in the middle of what shows
    // beneath the row, when the field lies deeper than that. The page never
    // backs up into the section before the one asked for. Answers whether the
    // document was too short to get there.
    function land(host) {
        measure();
        var line = stuckLine();
        var top = window.scrollY + host.getBoundingClientRect().top - line - 8;
        var marked = host.querySelector('.is-jump-target');
        if (marked) {
            var cell = marked.getBoundingClientRect();
            top = Math.max(top, window.scrollY + cell.top + cell.height / 2 - (line + window.innerHeight) / 2);
        }
        top = Math.max(0, Math.round(top));
        window.scrollTo({ top: top, behavior: 'instant' });
        return window.scrollY < top - 1;
    }
    // A jump settles as it starts and again as each section mounts. Every
    // placeholder before the target is read and waited on, since each moves
    // the target as it mounts. Those after it are read as the reader nears
    // them and are waited on only while the document is too short to land:
    // once they mount there is room (issue 1496).
    function settlePendingAnchor() {
        if (!pendingAnchor) {
            return;
        }
        var target = sectionFor(pendingAnchor.key);
        if (!target || target.dataset.lazyState === 'failed') {
            pendingAnchor = null;
            jumpedKey = null;
            return;
        }
        var before = 0;
        var after = [];
        main.querySelectorAll('[data-lazy]').forEach(function (placeholder) {
            if (placeholder === target || placeholder.dataset.lazyState === 'failed') {
                return;
            }
            if ((placeholder.compareDocumentPosition(target) & Node.DOCUMENT_POSITION_FOLLOWING) !== 0) {
                before += 1;
                mount(placeholder);
            } else {
                after.push(placeholder);
            }
        });
        if (target.hasAttribute('data-lazy')) {
            mount(target);
            return;
        }
        var short = land(target);
        var reached = after.filter(approaching);
        reached.forEach(function (placeholder) { mount(placeholder); });
        if (!before && !(short && reached.length)) {
            pendingAnchor = null;
        }
    }
    function focusSection(host) {
        var heading = host.querySelector('h2');
        if (!heading) {
            return;
        }
        heading.setAttribute('tabindex', '-1');
        try { heading.focus({ preventScroll: true }); } catch (_) { heading.focus(); }
    }
    // A report blocker's Edit (issue 898) lands on the control that clears
    // it, once edit mode has drawn that control.
    function focusControl(key, selector) {
        var navigation;
        function land(host) {
            if (navigation !== navigationVersion) {
                return;
            }
            var control = host.querySelector(selector);
            if (!control) {
                return;
            }
            control.scrollIntoView({ block: 'center' });
            try { control.focus({ preventScroll: true }); } catch (_) { control.focus(); }
        }
        // As jumpTo: a later navigation wins over a section still mounting.
        navigation = ++navigationVersion;
        var target = sectionFor(key);
        if (!target) {
            return;
        }
        if (target.hasAttribute('data-lazy')) {
            mount(target, land);
            return;
        }
        land(target);
    }
    // A jump to a report blocker outlines the cell recording its field
    // (data-field, a space-separated list), unfolding any panel folded over
    // it, and focuses its control while the record edits. The outline lasts
    // until the next jump; the jump's landing brings it into view. Answers
    // whether a control took focus.
    function markField(host, field) {
        record.querySelectorAll('.is-jump-target').forEach(function (cell) { cell.classList.remove('is-jump-target'); });
        var cell = host && field ? host.querySelector('[data-field~="' + field + '"]') : null;
        if (!cell) {
            return false;
        }
        for (var panel = cell.closest('[data-collapse]'); panel; panel = panel.parentElement && panel.parentElement.closest('[data-collapse]')) {
            var toggle = panel.classList.contains('is-collapsed') ? panel.querySelector('[data-collapse-toggle]') : null;
            if (toggle) { toggle.click(); }
        }
        cell.classList.add('is-jump-target');
        var control = cell.querySelector('.fi');
        if (!control) {
            return false;
        }
        try { control.focus({ preventScroll: true }); } catch (_) { control.focus(); }
        return true;
    }
    function jumpTo(key, focus, tab, field) {
        var navigation = ++navigationVersion;
        var target = sectionFor(key);
        if (!target) {
            return;
        }
        jumpedKey = ownerKey(key);
        pendingAnchor = { key: key };
        // The section as the jump asked for it: its tab open, its field
        // marked, focus in it. A later navigation wins over a section still
        // mounting.
        function arrive(host) {
            if (navigation !== navigationVersion) { return; }
            openSubTab(host, tab);
            if (!markField(host, field) && focus) { focusSection(host); }
        }
        if (target.hasAttribute('data-lazy')) {
            markField(null);
            mount(target, arrive);
        } else {
            arrive(target);
        }
        settlePendingAnchor();
        spy();
    }
    function spy() {
        var hosts = sections();
        if (!hosts.length) {
            return;
        }
        var line = readingLine() + 16;
        var current = ownerKey(hosts[0].getAttribute('data-section'));
        hosts.forEach(function (host) {
            if (host.getBoundingClientRect().top <= line) {
                current = ownerKey(host.getAttribute('data-section'));
            }
        });
        var atBottom = window.innerHeight + window.scrollY >= document.documentElement.scrollHeight - 40;
        if (atBottom) {
            current = ownerKey(hosts[hosts.length - 1].getAttribute('data-section'));
        }
        // The clicked link stays current only while the jump is still settling
        // or the page is clamped at its bottom. A settled jump scrolls by
        // scrollTo, which fires none of the events that end a jump, so the
        // highlight follows the page after one.
        if (jumpedKey && (pendingAnchor || atBottom)) {
            current = jumpedKey;
        } else {
            jumpedKey = null;
        }
        activeKey = current;
        links().forEach(function (link) {
            link.setAttribute('aria-current', link.getAttribute('data-section-link') === current ? 'true' : 'false');
        });
        updateSectionFields();
    }
    function updateSectionFields() {
        // The refresh partial's replay input carries the generic hook; the
        // Case's own forms carry the Case-named one.
        record.querySelectorAll('[data-case-section-field], [data-refresh-field="section"]').forEach(function (field) { field.value = activeKey; });
    }

    nav.addEventListener('click', function (event) {
        var link = event.target.closest('[data-section-link]');
        if (!link) {
            return;
        }
        event.preventDefault();
        jumpTo(link.getAttribute('data-section-link'), true);
    });
    document.addEventListener('click', function (event) {
        // An empty jump is an ordinary link.
        var jump = event.target.closest('[data-section-jump]:not([data-section-jump=""])');
        if (!jump || !record.contains(jump)) {
            return;
        }
        event.preventDefault();
        jumpTo(jump.getAttribute('data-section-jump'), true, jump.getAttribute('data-section-tab'), jump.getAttribute('data-section-field'));
    });

    var ticking = false;
    window.addEventListener('scroll', function () {
        if (ticking) {
            return;
        }
        ticking = true;
        window.setTimeout(function () {
            ticking = false;
            mountApproaching();
            spy();
        }, 80);
    }, { passive: true });
    ['wheel', 'touchstart', 'pointerdown', 'keydown'].forEach(function (name) {
        window.addEventListener(name, function () { pendingAnchor = null; jumpedKey = null; navigationVersion += 1; }, { passive: true });
    });
    // A jump still settling lands again in the new layout; a link held only
    // because the page stood at its bottom is let go.
    window.addEventListener('resize', function () {
        if (!pendingAnchor) {
            jumpedKey = null;
        }
        measure();
        settlePendingAnchor();
        spy();
    });
    if ('ResizeObserver' in window) {
        new ResizeObserver(measure).observe(block);
    }

    // ---- the edit session: save as you go, heartbeat, catching up ---------
    function caseForm() { return document.getElementById('case-edit-form'); }
    function editorFor(control) {
        var form = control.form || (control.closest ? control.closest('form') : null);
        return form && editorLabels[form.getAttribute('id')] ? form : null;
    }
    // A composite editor commits when focus leaves it or after an idle: its
    // parts are typed one after another, and it announces a change by
    // dispatching input on a hidden control, never change.
    var COMPOSITE = '[data-estimate-form], [data-damage-editor], [data-valuation-form], [data-valuation-card], [data-report-wording]';
    function compositeOf(control) {
        return control.closest ? control.closest(COMPOSITE) : null;
    }
    function queueBusy() {
        return submitting || commitTimer !== null || commitPending;
    }
    function scheduleCommit() {
        if (commitTimer !== null) { window.clearTimeout(commitTimer); }
        commitTimer = window.setTimeout(function () { commitTimer = null; commitNow(); }, COMMIT_IDLE_MS);
    }
    // A commit is the Case form's own submit, so everything a submit means
    // (the scale preview putting its cells back, the browser's own checks,
    // the in-place post) holds. A value the browser cannot accept is sent
    // nowhere: the status word says so, and what waited on the commit does
    // not run. Only a commit the operator asked for (Ctrl S, an action or a
    // link that waits on it) points at the value; an idle leaves focus alone.
    function commitNow(explicit) {
        if (commitTimer !== null) { window.clearTimeout(commitTimer); commitTimer = null; }
        var form = caseForm();
        if (!form || record.getAttribute('data-case-editing') !== 'true') { settleQueue(); return; }
        if (submitting) { commitPending = true; return; }
        if (!form.checkValidity()) {
            var invalid = Array.prototype.find.call(form.elements, function (control) {
                return control.willValidate && !control.validity.valid;
            });
            if (explicit) { form.reportValidity(); }
            setCommitStatus('refused', 'The change was not saved: ' + (invalid ? invalid.validationMessage : 'a value cannot be saved.'));
            abandonWaiters();
            return;
        }
        form.requestSubmit();
    }
    // Runs once nothing is in flight or waiting to commit. What waits reads
    // the Case as the operator has it, so it runs only once the change has
    // landed: a commit that is refused, cannot be sent or cannot be checked
    // abandons it (its abandon, when given, undoes what it began), and the
    // change stays on the page.
    function afterCommit(next, abandon) {
        if (!queueBusy()) { next(); return; }
        commitWaiters.push({ run: next, abandon: abandon });
        if (commitTimer !== null) { commitNow(true); }
    }
    function settleQueue() {
        if (submitting) { return; }
        if (commitPending) { commitPending = false; commitNow(); return; }
        if (commitTimer !== null) { return; }
        if (catchUpWanted) { catchUp(); return; }
        // What waits (Done, a link away, an action) draws the record or
        // leaves it, so the redraw a save asked for comes after it.
        if (redrawWanted && !commitWaiters.length) { catchUp({ afterSave: true }); return; }
        var waiters = commitWaiters;
        commitWaiters = [];
        waiters.forEach(function (waiter) { waiter.run(); });
    }
    function abandonWaiters() {
        var waiters = commitWaiters;
        commitWaiters = [];
        waiters.forEach(function (waiter) { if (waiter.abandon) { waiter.abandon(); } });
    }
    // A choice that only says the value will be typed (Manual entry at
    // Inspect at, a Custom labour rate) is not a value. Nothing is saved
    // until what is typed is: a save here changes nothing on the Case, and
    // the redraw that follows it would put the choice back on whichever one
    // the record matches. Left unsent, the choice holds its section.
    // A choice that qualifies a value still to be typed (the mileage's unit
    // with no mileage) is saved with that value, never alone: chosen
    // first it commits nothing, and no commit of another field makes it sent.
    function awaitsTypedValue(control) {
        var partner = control.getAttribute('data-typed-with');
        var typed = partner ? document.getElementById(partner) : null;
        return !!typed && typed.value.trim() === '';
    }
    function typedChoice(control) {
        if (awaitsTypedValue(control)) { return true; }
        var chosen = control.tagName === 'SELECT' ? control.options[control.selectedIndex]
            : control.checked ? control : null;
        return !!chosen && chosen.hasAttribute('data-typed-choice');
    }
    document.addEventListener('change', function (event) {
        var control = event.target;
        if (!editorFor(control)) { return; }
        if (typedChoice(control)) { return; }
        if (compositeOf(control)) { scheduleCommit(); return; }
        // A simple cell commits as it is left. A value the browser cannot
        // accept is said so there and then, and nothing is sent.
        if (typeof control.reportValidity === 'function' && !control.reportValidity()) { return; }
        commitNow();
    });
    document.addEventListener('change', function (event) {
        if (event.target && event.target.matches && event.target.matches('[data-task-when]')) {
            syncTaskWhen(event.target);
        }
    });
    document.addEventListener('input', function (event) {
        var control = event.target;
        if (!editorFor(control)) { return; }
        // A press on a radio is an input too, and a composite's would wait
        // out the idle and then save.
        if (typedChoice(control)) { return; }
        // Typing waits for the cell to be left; a script's fill (the damage
        // plan, a bank wording, a slider's figure) and a composite's typing
        // commit after the idle.
        if (!event.isTrusted || control.type === 'hidden' || compositeOf(control)) { scheduleCommit(); }
    });
    document.addEventListener('focusout', function (event) {
        if (commitTimer === null) { return; }
        var host = compositeOf(event.target);
        if (host && !(event.relatedTarget && host.contains(event.relatedTarget))) { commitNow(); }
    });
    // Closing the tab with a change not yet sent, or sent but not confirmed:
    // the change goes by beacon, and the lease lapses by server time.
    // A beacon behind a commit that did land carries the same
    // operation key, so the server answers it as a replay.
    window.addEventListener('pagehide', function () {
        if (commitTimer === null && !commitPending && !commitInFlight) { return; }
        var form = caseForm();
        if (form && typeof navigator.sendBeacon === 'function') {
            var body = new FormData(form);
            withoutUnchangedWording(form, body);
            navigator.sendBeacon(form.getAttribute('action') || window.location.href, body);
        }
    });
    // The ribbon's status word: what the last commit did.
    function setCommitStatus(kind, text) {
        commitStatus = kind ? { kind: kind, text: text } : null;
        paintCommitStatus();
    }
    function paintCommitStatus() {
        var line = record.querySelector('[data-lease-line]');
        if (!line) { return; }
        line.classList.remove('is-refused');
        if (!commitStatus) { line.hidden = true; line.textContent = ''; return; }
        var words = commitStatus.kind === 'saving' ? line.getAttribute('data-lease-saving-text')
            : commitStatus.kind === 'saved' ? (line.getAttribute('data-lease-saved-text') || '') + ' ' + commitStatus.text
            : commitStatus.text;
        line.textContent = words || '';
        line.classList.toggle('is-refused', commitStatus.kind === 'refused');
        line.hidden = !words;
    }
    function clockNow() {
        var now = new Date();
        return (now.getHours() < 10 ? '0' : '') + now.getHours() + ':' + (now.getMinutes() < 10 ? '0' : '') + now.getMinutes();
    }
    // With script the ribbon's Save now is the commit's own submit, reached
    // by Ctrl S and by Enter in a cell; without script it is the save. It is
    // drawn and hidden here, as the estimate import's fallback is.
    function bindEditControls() {
        var saveNow = record.querySelector('[data-case-save-now]');
        if (saveNow) { saveNow.hidden = true; }
        paintCommitStatus();
    }

    var heartbeat = null;
    var heartbeatGeneration = 0;
    var heartbeatOnVisible = null;
    function stopHeartbeat() {
        heartbeatGeneration += 1;
        if (heartbeat) {
            window.clearInterval(heartbeat);
            heartbeat = null;
        }
        if (heartbeatOnVisible) {
            document.removeEventListener('visibilitychange', heartbeatOnVisible);
            heartbeatOnVisible = null;
        }
    }
    function bindHeartbeat() {
        stopHeartbeat();
        var form = record.querySelector('[data-case-heartbeat]');
        if (!form) {
            return;
        }
        var seconds = parseInt(form.getAttribute('data-heartbeat-seconds'), 10);
        if (!(seconds > 0)) {
            return;
        }
        var generation = heartbeatGeneration;
        // Editing never expires while the page is open: a beat keeps the
        // lease, and picks up one that lapsed while nobody claimed it.
        function beat() {
            if (!heartbeat || generation !== heartbeatGeneration) {
                return;
            }
            fetch(form.getAttribute('action') || window.location.href, {
                method: 'POST',
                body: new FormData(form),
                credentials: 'same-origin',
                redirect: 'manual'
            }).then(function (response) {
                if (generation !== heartbeatGeneration) {
                    return;
                }
                // A redirect answer is the sign-in page: the session has
                // ended and no later beat can renew the lease. It is not
                // followed, so a stale tab costs no sign-in GET.
                if (response.type === 'opaqueredirect') {
                    stopHeartbeat();
                    return;
                }
                // The answer is the Case's version: system work that moved it
                // is drawn as the page catches up.
                if (response.ok) {
                    return response.json().then(function (answer) {
                        if (generation === heartbeatGeneration && answer
                            && Number(answer.version) > Number(record.getAttribute('data-case-version'))) {
                            requestCatchUp();
                        }
                    });
                }
                // 409 is the lease held by someone else now: the page draws
                // the Case as it stands, keeping what the operator typed. 403
                // and 404 (a Case that no longer exists, a stale tab after a
                // wipe) end the beat. Anything else - a faulted request, a
                // replica restarting - says nothing about the lease, and the
                // next beat settles it.
                if (response.status === 409) {
                    stopHeartbeat();
                    requestCatchUp();
                } else if (response.status === 403 || response.status === 404) {
                    stopHeartbeat();
                }
            }).catch(function () {
                // One failed beat is not a lost lease; the next beat settles it.
            });
        }
        heartbeat = window.setInterval(beat, seconds * 1000);
        heartbeatOnVisible = function () {
            if (!document.hidden) {
                beat();
            }
        };
        document.addEventListener('visibilitychange', heartbeatOnVisible);
    }

    // ---- requests to edit --------------------
    // A second editor on a Case a member of staff holds asks rather than
    // taking it. One held request (the long poll) per editing or
    // asking page tells the holder of a request within a second, and the
    // asking page of its answer. The holder answers in a popup only Accept
    // or Deny closes; a hidden tab flashes its title and raises a
    // desktop notification where it may. The asking page never
    // claims a Case because it saw it free: only an accepted request hands
    // it the lease.
    var WATCH_RETRY_MS = 5000;
    var watchGeneration = 0;
    var watchRunning = false;
    var watchStamp = null;
    var watchTimer = null;
    var watchAbort = null;
    var editRequestShown = null;
    var titleFlash = null;
    var notificationAsked = false;
    function editRequestDialog() {
        return document.querySelector('[data-dialog="case-edit-request-dialog"]');
    }
    function stopEditWatch() {
        watchGeneration += 1;
        watchRunning = false;
        if (watchTimer !== null) {
            window.clearTimeout(watchTimer);
            watchTimer = null;
        }
        if (watchAbort) {
            watchAbort.abort();
            watchAbort = null;
        }
    }
    function bindEditWatch() {
        if (!record.querySelector('[data-case-edit-watch]')) {
            stopEditWatch();
            endEditRequest();
            return;
        }
        // The held request outlives a redraw of its form, and the stamp is
        // what the page last saw, so the next ask answers only a change.
        if (watchRunning) {
            return;
        }
        watchRunning = true;
        var generation = watchGeneration;
        function later() {
            if (generation === watchGeneration) {
                watchTimer = window.setTimeout(ask, WATCH_RETRY_MS);
            }
        }
        function ask() {
            watchTimer = null;
            if (generation !== watchGeneration) {
                return;
            }
            var form = record.querySelector('[data-case-edit-watch]');
            if (!form) {
                stopEditWatch();
                return;
            }
            var body = new FormData(form);
            if (watchStamp) {
                body.set('stamp', watchStamp);
            }
            var controller = typeof AbortController === 'function' ? new AbortController() : null;
            watchAbort = controller;
            fetch(form.getAttribute('action') || window.location.href, {
                method: 'POST',
                body: body,
                credentials: 'same-origin',
                redirect: 'manual',
                headers: { 'X-Requested-With': 'fetch' },
                signal: controller ? controller.signal : undefined
            }).then(function (response) {
                if (generation !== watchGeneration) {
                    return;
                }
                // A redirect answer is the sign-in page, and 403 or 404 a
                // Case this page may no longer watch: the watch ends.
                if (response.type === 'opaqueredirect' || response.status === 403 || response.status === 404) {
                    stopEditWatch();
                    return;
                }
                if (!response.ok) {
                    later();
                    return;
                }
                return response.text().then(function (text) {
                    if (generation !== watchGeneration) {
                        return;
                    }
                    // An empty answer is the host restarting: ask again
                    // once it is back.
                    var answer = null;
                    try { answer = text ? JSON.parse(text) : null; } catch (_) { answer = null; }
                    if (!answer) {
                        later();
                        return;
                    }
                    if (answer.stamp) {
                        watchStamp = answer.stamp;
                    }
                    onEditWatch(answer);
                    ask();
                });
            }).catch(function () {
                // A faulted ask says nothing about the Case; a stopped watch
                // (an aborted ask) stays stopped.
                later();
            });
        }
        ask();
    }
    function onEditWatch(answer) {
        var holder = answer.holder || null;
        var request = answer.request || null;
        if (record.querySelector('[data-case-heartbeat]')) {
            // The page is editing: it is the holder a request asks.
            if (holder && !holder.isViewer) {
                // Someone else holds the Case now (a Take over anyway): the
                // page draws it as it stands, keeping what the operator
                // typed. A lease that lapsed with nobody holding it
                // is the heartbeat's to pick up again.
                endEditRequest();
                stopHeartbeat();
                requestCatchUp();
                return;
            }
            if (request && request.state === 'pending' && !request.isViewer) {
                showEditRequest(request);
            } else {
                endEditRequest();
            }
            return;
        }
        // The asking page acts on an answer that differs from what it drew.
        var form = record.querySelector('[data-case-edit-watch]');
        var drawn = form ? form.getAttribute('data-edit-request-drawn') || '' : '';
        var state = request && request.isViewer ? request.state : '';
        if (state === drawn) {
            return;
        }
        if (state === 'accepted' && holder && holder.isViewer) {
            enterHandedLease();
            return;
        }
        if (state === 'declined' && form && typeof window.pegasusToast === 'function') {
            var declined = form.getAttribute('data-edit-request-declined-text');
            if (declined) {
                window.pegasusToast(declined);
            }
        }
        // Declined, withdrawn, unanswered (the ribbon then offers Take over
        // anyway) or ended: the ribbon draws what the viewer may do now.
        requestCatchUp();
    }
    // The lease the holder handed over is taken up as Edit Case takes it, by
    // a post the whole record is drawn again from: the claim form's, which
    // resumes the viewer's own lease, or, where the ribbon drew the waiting
    // line or Take over anyway instead, Refresh, whose read resumes it too.
    // A catch up would redraw the sections one by one into edit mode.
    function enterHandedLease() {
        afterCommit(function () {
            if (record.getAttribute('data-case-editing') === 'true') {
                return;
            }
            var claim = record.querySelector('[data-case-edit-form]');
            var form = claim && !claim.querySelector('[name="takeOver"]')
                ? claim
                : record.querySelector('[data-refresh-form]');
            if (form) {
                form.requestSubmit();
            } else {
                requestCatchUp();
            }
        });
    }
    function showEditRequest(request) {
        var dialog = editRequestDialog();
        if (!dialog) {
            return;
        }
        var name = request.requester || 'AI';
        var text = (dialog.getAttribute('data-edit-request-asks') || '').split('{name}').join(name);
        var line = dialog.querySelector('[data-edit-request-text]');
        if (line) {
            line.textContent = text;
        }
        Array.prototype.forEach.call(dialog.querySelectorAll('[data-edit-request-id]'), function (input) {
            input.value = request.id;
        });
        var same = editRequestShown && editRequestShown.id === request.id;
        editRequestShown = {
            id: request.id,
            text: text,
            flash: (dialog.getAttribute('data-edit-request-flash') || '').split('{name}').join(name),
            notification: same ? editRequestShown.notification : null
        };
        if (dialog.hidden && typeof dialog.pegasusOpen === 'function') {
            // Focus goes back to where the operator was once it is answered.
            var from = document.activeElement && document.activeElement !== document.body ? document.activeElement : undefined;
            dialog.pegasusOpen(from);
        }
        alertHiddenPage();
    }
    function endEditRequest() {
        stopTitleFlash();
        if (editRequestShown && editRequestShown.notification) {
            editRequestShown.notification.close();
        }
        editRequestShown = null;
        var dialog = editRequestDialog();
        if (dialog && !dialog.hidden && typeof dialog.pegasusClose === 'function') {
            dialog.pegasusClose();
        }
    }
    // While the tab is not in view the holder is told twice: the title
    // alternates every second, and a desktop notification is raised once
    // per request where permission was granted.
    function alertHiddenPage() {
        var shown = editRequestShown;
        if (!shown || !document.hidden) {
            return;
        }
        startTitleFlash(shown.flash);
        if (shown.notification || !('Notification' in window) || Notification.permission !== 'granted') {
            return;
        }
        try {
            var watch = record.querySelector('[data-case-edit-watch]');
            var caseId = watch && watch.elements.namedItem('id') ? watch.elements.namedItem('id').value : '';
            var notice = new Notification('Pegasus', { body: shown.text, tag: 'pegasus-edit-request-' + caseId });
            notice.onclick = function () {
                window.focus();
                notice.close();
            };
            shown.notification = notice;
        } catch (_) {
            // A browser that will not raise it still flashes the title.
        }
    }
    function startTitleFlash(words) {
        if (titleFlash || !words) {
            return;
        }
        var original = document.title;
        var flashed = words + ' · ' + original;
        var on = true;
        document.title = flashed;
        titleFlash = {
            original: original,
            timer: window.setInterval(function () {
                on = !on;
                document.title = on ? flashed : original;
            }, 1000)
        };
    }
    function stopTitleFlash() {
        if (!titleFlash) {
            return;
        }
        window.clearInterval(titleFlash.timer);
        document.title = titleFlash.original;
        titleFlash = null;
    }
    document.addEventListener('visibilitychange', function () {
        if (document.hidden) {
            alertHiddenPage();
        } else {
            stopTitleFlash();
        }
    });
    // Permission for the notification is asked once, on the first gesture
    // inside edit mode.
    function askNotificationPermission() {
        if (notificationAsked || record.getAttribute('data-case-editing') !== 'true') {
            return;
        }
        notificationAsked = true;
        if (!('Notification' in window) || Notification.permission !== 'default') {
            return;
        }
        try {
            var asked = Notification.requestPermission();
            if (asked && typeof asked.catch === 'function') {
                asked.catch(function () { /* Refused: the title still flashes. */ });
            }
        } catch (_) {
            // A browser that cannot ask still flashes the title.
        }
    }
    record.addEventListener('pointerdown', askNotificationPermission, true);
    record.addEventListener('keydown', askNotificationPermission, true);
    // The popup is a decision, not a notice: Escape and a click
    // beside it, which close every other dialog, do nothing here. Capture on
    // the window runs before the dialog's own listeners.
    window.addEventListener('keydown', function (event) {
        var dialog = editRequestDialog();
        if (event.key === 'Escape' && dialog && !dialog.hidden) {
            event.preventDefault();
            event.stopPropagation();
        }
    }, true);
    window.addEventListener('click', function (event) {
        var dialog = editRequestDialog();
        if (dialog && !dialog.hidden && event.target === dialog) {
            event.stopPropagation();
        }
    }, true);
    // Accept or Deny. Accept hands the Case over with every change on it,
    // so a change not yet sent lands first, and the page then draws
    // the Case read-only with the one asking editing; a refused change keeps
    // the popup open. Deny closes the popup and editing carries on. A
    // request already gone, or a lease already lost, draws the Case as it
    // stands.
    document.addEventListener('submit', function (event) {
        var form = event.target;
        if (!(form instanceof HTMLFormElement) || !form.hasAttribute('data-edit-request-form')) {
            return;
        }
        event.preventDefault();
        var dialog = editRequestDialog();
        if (!dialog || dialog.getAttribute('data-edit-request-answering') === 'true') {
            return;
        }
        var accept = form.getAttribute('data-edit-request-form') === 'accept';
        dialog.setAttribute('data-edit-request-answering', 'true');
        busy(form, event.submitter || null);
        function settled() {
            dialog.removeAttribute('data-edit-request-answering');
            idle(form);
        }
        function post() {
            // The form is read now: a commit that landed meanwhile moved its
            // lease token on.
            var current = dialog.querySelector('form[data-edit-request-form="' + (accept ? 'accept' : 'decline') + '"]') || form;
            // Accept holds the queue, as an action does, so no commit
            // follows it under a lease it is handing over.
            if (accept) {
                submitting = true;
            }
            fetch(current.getAttribute('action') || window.location.href, {
                method: 'POST',
                body: new FormData(current),
                credentials: 'same-origin',
                redirect: 'manual',
                headers: { 'X-Requested-With': 'fetch' }
            }).then(function (response) {
                if (response.status === 204 || response.status === 409) {
                    endEditRequest();
                    if (accept && response.status === 204) {
                        stopHeartbeat();
                        stopEditWatch();
                    }
                    if (accept || response.status === 409) {
                        requestCatchUp();
                    }
                    return;
                }
                throw new Error(response.status === 403 || response.status === 404
                    ? 'The action is unavailable or no longer permitted.'
                    : 'The server could not confirm the action.');
            }).catch(function (error) {
                showActionError(error.message);
            }).finally(function () {
                settled();
                if (accept) {
                    submitting = false;
                    settleQueue();
                }
            });
        }
        if (accept) {
            afterCommit(post, settled);
        } else {
            post();
        }
    });
    // Ask to edit posts by fetch and the ribbon is drawn again from the
    // Case: the waiting line once the request is raised, or what the Case
    // now offers (Edit Case on a free Case, Take over on the AI's lease).
    document.addEventListener('submit', function (event) {
        var form = event.target;
        if (!(form instanceof HTMLFormElement) || !form.hasAttribute('data-case-request-edit') || !record.contains(form)) {
            return;
        }
        event.preventDefault();
        if (form.getAttribute('data-inplace-submitting') === 'true') {
            return;
        }
        form.setAttribute('data-inplace-submitting', 'true');
        busy(form, event.submitter || form.querySelector('[data-case-ask-to-edit]'));
        fetch(form.getAttribute('action') || window.location.href, {
            method: 'POST',
            body: new FormData(form),
            credentials: 'same-origin',
            redirect: 'manual',
            headers: { 'X-Requested-With': 'fetch', 'Accept': 'application/json' }
        }).then(function (response) {
            if (response.status === 403 || response.status === 404) {
                throw new Error('The action is unavailable or no longer permitted.');
            }
            if (response.type === 'opaqueredirect' || !response.ok) {
                throw new Error('The server could not confirm the action.');
            }
            return response.json();
        }).then(function (answer) {
            if (answer && answer.state === 'refused') {
                showActionError('The server could not confirm the action.');
            }
        }).catch(function (error) {
            showActionError(error.message);
        }).finally(function () {
            form.removeAttribute('data-inplace-submitting');
            idle(form);
            requestCatchUp();
        });
    });
    // The asking page withdraws its request as it goes, so the holder is
    // not asked on behalf of a page nobody is watching.
    window.addEventListener('pagehide', function () {
        var withdraw = record.querySelector('[data-case-edit-withdraw]');
        if (withdraw && typeof navigator.sendBeacon === 'function') {
            navigator.sendBeacon(withdraw.getAttribute('action') || window.location.href, new FormData(withdraw));
        }
    });

    // A control holds a value not yet sent while it differs from its
    // default: the value it was drawn with, or, for a Case control, the one
    // its last landed commit sent. Script-filled hidden controls belong to a
    // composite, which holds the queue until its commit lands.
    function unsentControl(control) {
        if (control.type === 'checkbox' || control.type === 'radio') { return control.checked !== control.defaultChecked; }
        if (control.tagName === 'SELECT') {
            // A single choice drawn with no option marked shows its first:
            // the Repair Spec's blank line is one, and held its section
            // against every catch up while it counted as unsent.
            var first = !control.multiple && !Array.prototype.some.call(control.options, function (option) { return option.defaultSelected; });
            return Array.prototype.some.call(control.options, function (option, index) {
                return option.selected !== (first ? index === 0 : option.defaultSelected);
            });
        }
        if (control.type === 'hidden' || control.type === 'file' || typeof control.defaultValue !== 'string') { return false; }
        return control.value !== control.defaultValue;
    }
    // A section with an action in flight outside the queue (a card's Get
    // valuation, busy on its own button) stays as it is too: drawn afresh,
    // the answer would fill a card no longer on the page. The catch up after
    // the next landed commit draws it once nothing is busy.
    function holdsUnsent(host) {
        return !!host.querySelector('[data-busy]')
            || Array.prototype.some.call(host.querySelectorAll('input, select, textarea'), unsentControl);
    }
    // A helper control with no form of its own (an impact row, the salvage
    // slider, the rate box, the Contract tick) sends its value through a
    // hidden field of the Case form, so the commit that carried the field
    // sent the helper too. Left out, it stayed unsent for good once touched
    // and its section was never drawn again: Settlement kept an Engineer's
    // Value the Case had moved on from. The scale preview's slider is
    // applied by its own form, never by a commit, and keeps holding.
    function helperControls() {
        return Array.prototype.filter.call(main.querySelectorAll('input, select, textarea'), function (control) {
            return !control.form && !control.closest('[data-estimate-scale]');
        });
    }
    function sendingState(form) {
        return Array.prototype.slice.call(form.elements).concat(helperControls()).map(function (control) {
            return {
                control: control,
                value: control.value,
                checked: control.checked,
                selected: control.tagName === 'SELECT'
                    ? Array.prototype.map.call(control.options, function (option) { return option.selected; })
                    : null
            };
        });
    }
    // A landed commit makes what it sent each control's default; a control
    // changed since it was sent keeps its difference, still to be sent. A
    // default already holding it is left alone: a textarea's default is its
    // text, and writing it moves the caret of one the operator is in.
    function markSent(sent) {
        (sent || []).forEach(function (state) {
            var control = state.control;
            if (awaitsTypedValue(control)) { return; }
            if (control.type === 'checkbox' || control.type === 'radio') {
                if (control.checked === state.checked) { control.defaultChecked = state.checked; }
            } else if (control.tagName === 'SELECT') {
                var same = Array.prototype.every.call(control.options, function (option, index) {
                    return option.selected === state.selected[index];
                });
                if (same) {
                    Array.prototype.forEach.call(control.options, function (option) { option.defaultSelected = option.selected; });
                }
            } else if (control.type !== 'hidden' && control.type !== 'file' && typeof control.defaultValue === 'string'
                && control.value === state.value && control.defaultValue !== state.value) {
                control.defaultValue = state.value;
            }
        });
    }
    // The report's wording blocks travel with a commit only when the Engineer
    // changed them since they were drawn or last landed (#1800): rows
    // drawn before the report stopped projecting would otherwise refuse a
    // commit that never touched them. Wording the Case refused because its
    // report is not ready does not travel again as it stands (#1814),
    // or it would refuse every save after it, the one that makes the report
    // ready among them. Returns what was sent, which a landed commit makes
    // the panel's baseline.
    function withoutUnchangedWording(form, body) {
        var panel = form.getAttribute('id') === 'case-edit-form' ? record.querySelector('[data-report-wording]') : null;
        var wording = panel ? panel.pegasusWording : null;
        if (!wording) { return null; }
        if (wording.changed()) {
            asComposed(panel, body);
            return { panel: panel, state: wording.state() };
        }
        Array.from(body.keys()).forEach(function (name) {
            if (name.indexOf('wordingEdits[') === 0) { body.delete(name); }
        });
        return null;
    }
    // A block still showing the sentence or the heading the page drew it with
    // travels with them blank, which the Save stores as no change: the block
    // keeps tracking its fields. The Save compares what it is sent with the
    // sentence as composed now, so a section kept on screen while the Case
    // moved on would otherwise store its out-of-date sentences as the
    // Engineer's own (issue 2042). Only what is sent changes; the page shows
    // what it showed.
    function asComposed(panel, body) {
        function same(shown, drawn) {
            return !!drawn && shown.replace(/\r\n?/g, '\n').trim() === drawn.replace(/\r\n?/g, '\n').trim();
        }
        panel.querySelectorAll('[data-wording-row]').forEach(function (row) {
            var text = row.querySelector('[data-wording-text]');
            if (text && same(text.value, row.getAttribute('data-wording-composed'))) { body.set(text.name, ''); }
            var title = row.querySelector('input.wbt');
            if (title && same(title.value, row.getAttribute('data-wording-heading'))) { body.set(title.name, ''); }
        });
    }
    function requestCatchUp() {
        catchUpWanted = true;
        if (!queueBusy()) { settleQueue(); }
    }
    // The control the operator is in keeps its place and what they have
    // typed into it. A control with no id (a decision's radio, the salvage
    // slider) is found again by its place in its section, when the redrawn
    // section has the same kind of control there. A report wording block's
    // controls are named and ided by the block's place in the Case's order,
    // which a move changes: they are found again in the block of the same
    // key, and a name's index is not part of its kind.
    var FOCUSABLE = 'a[href], button, input, select, textarea, [tabindex]';
    function focusKind(control) {
        return control.tagName + '|' + (control.getAttribute('name') || '').replace(/\[\d+\]/g, '[]') + '|' + (control.getAttribute('data-radio-value') || '');
    }
    function wordingBlock(key) {
        return Array.prototype.find.call(main.querySelectorAll('[data-wording-block]'), function (block) {
            return block.getAttribute('data-wording-block') === key;
        }) || null;
    }
    function focusedControl() {
        var control = document.activeElement;
        if (!control || !main || !main.contains(control)) { return null; }
        var host = control.id ? null : control.closest('.record-section[id]');
        if (!control.id && !host) { return null; }
        var block = control.closest('[data-wording-block]');
        return {
            id: control.id,
            section: host ? host.id : null,
            index: host ? Array.prototype.indexOf.call(host.querySelectorAll(FOCUSABLE), control) : -1,
            block: block ? block.getAttribute('data-wording-block') : null,
            inBlock: block ? Array.prototype.indexOf.call(block.querySelectorAll(FOCUSABLE), control) : -1,
            kind: focusKind(control),
            typed: typeof control.defaultValue === 'string' && control.type !== 'hidden' && control.value !== control.defaultValue,
            value: control.value,
            start: control.selectionStart,
            end: control.selectionEnd
        };
    }
    function refocus(saved) {
        if (!saved) { return; }
        var host = saved.section ? document.getElementById(saved.section) : null;
        var block = saved.block !== null ? wordingBlock(saved.block) : null;
        var control = saved.block !== null ? (block ? block.querySelectorAll(FOCUSABLE)[saved.inBlock] : null)
            : saved.id ? document.getElementById(saved.id)
            : host && saved.index >= 0 ? host.querySelectorAll(FOCUSABLE)[saved.index] : null;
        if (!control || control === document.activeElement || focusKind(control) !== saved.kind) { return; }
        if (saved.typed) { control.value = saved.value; }
        control.focus({ preventScroll: true });
        try {
            if (saved.start !== null && saved.start !== undefined) { control.setSelectionRange(saved.start, saved.end); }
        } catch (_) { /* Not every control has a selection. */ }
    }
    // What the operator has open where a redraw they did not ask for (a
    // save's answer, a catch up) draws the record again: the menus and
    // disclosures standing open, a box with an id holding a value not yet
    // sent, and how far the aside and its Report not ready list are
    // scrolled. Each is found again in the drawing that replaces it and put
    // back as it was. An action's own redraw keeps none of it, so the menu
    // whose action ran closes.
    var SCROLLED = ['[data-case-aside]', '[data-case-aside] [data-report-not-ready] > .panel-body', '[data-case-aside] [data-pins-scroll]'];
    // A disclosure is found again by its id, by a control with an id inside
    // it (a tag picker's New tag box), or by its own data attributes and
    // its place among the disclosures like it under the nearest element
    // with an id.
    function disclosure(details) {
        if (details.id) { return { id: details.id }; }
        var named = details.querySelector('[id]');
        if (named) { return { inside: named.id }; }
        var scope = details.parentElement ? details.parentElement.closest('[id]') : null;
        var like = 'details' + Array.prototype.filter.call(details.attributes, function (attribute) {
            return attribute.name.indexOf('data-') === 0;
        }).map(function (attribute) { return '[' + attribute.name + ']'; }).join('');
        return { scope: scope ? scope.id : null, like: like, at: Array.prototype.indexOf.call((scope || document).querySelectorAll(like), details) };
    }
    function findDisclosure(key) {
        if (key.id) { return document.getElementById(key.id); }
        if (key.inside) {
            var named = document.getElementById(key.inside);
            return named ? named.closest('details') : null;
        }
        var scope = key.scope ? document.getElementById(key.scope) : document;
        return scope ? scope.querySelectorAll(key.like)[key.at] || null : null;
    }
    function openWork() {
        var active = document.activeElement;
        return {
            menus: Array.prototype.map.call(record.querySelectorAll('details[open]'), function (details) {
                // Focus in a section is the catch up's to put back (refocus).
                var inside = details.contains(active) && !main.contains(active);
                return {
                    key: disclosure(details),
                    focus: inside ? Array.prototype.indexOf.call(details.querySelectorAll('summary, ' + FOCUSABLE), active) : -1
                };
            }),
            values: Array.prototype.filter.call(record.querySelectorAll('input[id], textarea[id]'), unsentControl).map(function (control) {
                return { id: control.id, control: control, kind: focusKind(control), value: control.value, checked: control.checked };
            }),
            scrolls: SCROLLED.map(function (selector) {
                var scroller = document.querySelector(selector);
                return scroller ? scroller.scrollTop : 0;
            })
        };
    }
    function putOpenWorkBack(held) {
        if (!held) { return; }
        held.values.forEach(function (was) {
            var control = document.getElementById(was.id);
            if (!control || control === was.control || unsentControl(control) || focusKind(control) !== was.kind) { return; }
            if (control.type === 'checkbox' || control.type === 'radio') { control.checked = was.checked; } else { control.value = was.value; }
        });
        held.menus.forEach(function (was) {
            var details = findDisclosure(was.key);
            if (!details || details.open) { return; }
            details.open = true;
            var item = was.focus >= 0 ? details.querySelectorAll('summary, ' + FOCUSABLE)[was.focus] : null;
            if (item && (!document.activeElement || document.activeElement === document.body)) { item.focus({ preventScroll: true }); }
        });
        SCROLLED.forEach(function (selector, index) {
            var scroller = document.querySelector(selector);
            if (scroller && held.scrolls[index]) { scroller.scrollTop = held.scrolls[index]; }
        });
    }
    // The page drawn again as the Case now stands, holding the queue so no
    // commit or action reads a half-drawn record. A section holding a value
    // not yet sent stays as the operator has it. After a save of the
    // operator's own, Files and Notes stay as loaded: neither shows a value
    // the Save form holds, and system work reaches them by the heartbeat.
    function catchUp(options) {
        var afterSave = !catchUpWanted && !!(options && options.afterSave);
        catchUpWanted = false;
        redrawWanted = false;
        submitting = true;
        // A ?dialog= the page was opened with opened its dialog once; a
        // catch up never opens one again.
        var current = new URL(window.location.href);
        current.searchParams.delete('dialog');
        fetch(current.toString(), {
            credentials: 'same-origin', headers: { 'X-Requested-With': 'fetch', 'Accept': 'text/html' }
        }).then(function (response) {
            if (!response.ok || !samePage(response.url || window.location.href)) { throw new Error('catch up: ' + response.status); }
            return response.text();
        }).then(function (html) {
            // A change made while this read was in flight waits to be sent,
            // and a hidden field a script filled does not hold its section:
            // drawn now, the section would lose the change and the commit
            // would send the page as it was. The commit goes first and the
            // page catches up after it.
            if (commitTimer !== null || commitPending) {
                if (afterSave) { redrawWanted = true; } else { catchUpWanted = true; }
                return;
            }
            // The control the operator is in now, not when the read began:
            // they may have moved on while it was in flight.
            var focused = focusedControl();
            if (swap(html, null, null, { catchUp: true, afterSave: afterSave })) { refocus(focused); }
        }).catch(function () {
            // The next beat or commit catches up again.
        }).finally(function () {
            submitting = false;
            settleQueue();
        });
    }

    // ---- in-place actions: every form in the record posts by fetch and the
    //      record's parts are swapped for the response's (v25 decision 3) ----
    function anchor() {
        var line = readingLine() + 8;
        var best = null;
        sections().forEach(function (host) {
            var rect = host.getBoundingClientRect();
            if (rect.top <= line && rect.bottom > line) {
                best = { key: host.getAttribute('data-section'), top: rect.top };
            }
        });
        return best;
    }
    function keep(saved) {
        if (!saved) {
            return;
        }
        var host = sectionFor(saved.key);
        if (!host) {
            return;
        }
        // Instant, never 'auto': the page's smooth scroll-behavior would paint
        // the swapped page at the old offset first and then glide back — the
        // jump to the top and back on Edit. This lands before the first paint.
        window.scrollBy({ top: host.getBoundingClientRect().top - saved.top, behavior: 'instant' });
    }

    // The toasts the notices now on the page ask for: what was done, work not
    // yet finished, and a refusal the server rendered.
    function announceNotices() {
        var confirmation = document.querySelector('[data-case-notices] [data-confirmation]');
        if (confirmation && typeof window.pegasusToast === 'function') {
            var text = confirmation.querySelector('span');
            if (text) { window.pegasusToast(text.textContent.trim()); }
        }
        // Work the server reports as not yet finished is announced in amber.
        var warning = document.querySelector('[data-case-notices] [data-case-warning]');
        if (warning && typeof window.pegasusToast === 'function') {
            var warningText = warning.querySelector('span');
            if (warningText) { window.pegasusToast(warningText.textContent.trim(), 'warning'); }
        }
        // Only a refusal the server rendered into the swapped-in notices;
        // showActionError has already toasted its own [data-inplace-error].
        var alertNotice = document.querySelector('[data-case-notices] [role="alert"]:not([data-inplace-error])');
        if (alertNotice && typeof window.pegasusToast === 'function') {
            var alertText = alertNotice.textContent.trim();
            if (alertText) { window.pegasusToast(alertText, 'danger'); }
        }
    }

    var swapRoots = ['[data-case-notices]', '[data-case-ribbon-facts]', '[data-case-ribbon-actions]', '#case-main', '[data-case-aside]', '[data-case-dialogs]', '[data-case-viewer-host]'];
    // The inputs a commit consumes or moves on (its authority, the valuation
    // calculation the page opened on) are copied from the response's Save
    // form into the one the operator keeps typing in, so the next commit
    // carries the Case's new version, lease and operation key. An input may
    // sit in its section and belong to the form by its form attribute (the
    // valuation's opening calculation), so both sides go by ownership. The
    // form's id is read as its attribute: the form posts a control named id,
    // which form.id would return instead.
    function carryForward(parsed, command) {
        var form = caseForm();
        var id = form ? form.getAttribute('id') : null;
        if (!form || !parsed.getElementById(id)) { return; }
        var written = parsed.querySelector('[data-estimate-written]');
        var detail = {
            estimateRows: command && command.estimateRows ? command.estimateRows : null,
            written: written ? written.value : ''
        };
        var owned = '#' + id + ' [data-carry-forward], [data-carry-forward][form="' + id + '"]';
        Array.prototype.forEach.call(parsed.querySelectorAll(owned), function (input) {
            var current = form.elements.namedItem(input.name);
            if (current && current.hasAttribute && current.hasAttribute('data-carry-forward')) {
                current.value = input.value;
                // A section that draws from what was carried redraws now.
                current.dispatchEvent(new CustomEvent('pegasus:carried-forward', { bubbles: true, detail: detail }));
            }
        });
    }
    function swap(html, command, preferred, options) {
        glassRefreshGeneration += 1;
        var parsed = new DOMParser().parseFromString(html, 'text/html');
        var incoming = parsed.querySelector('[data-case-record]');
        if (!incoming) {
            return false;
        }
        // A pin's own confirmation is said by its toast alone (v60), so it is
        // taken out before it is drawn and the page does not move for it.
        if (options && options.takeConfirmation) {
            var said = parsed.querySelector('[data-case-notices] [data-confirmation]');
            if (said) {
                options.takeConfirmation(said.querySelector('span').textContent.trim());
                said.remove();
            }
        }
        var incomingVersion = incoming.getAttribute('data-case-version');
        var commit = null;
        try { commit = JSON.parse(incoming.getAttribute('data-editor-commit') || 'null'); } catch (_) { /* An unrecognised response cannot confirm a commit. */ }
        var confirmed = command && commit && commit.editor === command.editor
            && commit.operationKey === command.operationKey && String(commit.expectedVersion) === command.expectedVersion;
        // The Case may stand past the commit's own version: system work moved
        // it under the lease, and the page catches up with that next.
        var mayAdvance = confirmed && Number(incomingVersion) >= Number(commit.version)
            && incoming.getAttribute('data-case-editing') === 'true';
        var isCommit = !!command && command.editor === 'case-edit-form'
            && record.getAttribute('data-case-editing') === 'true';
        // A commit that landed redraws at once what its answer carries: the
        // notices, the ribbon, the aside and the dialogs; the sections follow
        // by a catch up once nothing waits. A refused commit redraws only the
        // notices and the aside, so the typed value stays for another go.
        // Anything else, a commit whose session ended included, is the whole
        // record as the server now draws it.
        var commitLanded = isCommit && mayAdvance;
        var commitRefused = isCommit && !confirmed;
        // Catching up redraws each section that holds nothing unsent, with
        // the dialogs drawn after it unless one is open. A session that ended
        // (a colleague took the Case over) keeps every section, so what the
        // operator typed stays to copy.
        var catchingUp = !!(options && options.catchUp);
        var afterSave = catchingUp && !!options.afterSave;
        var editingEnded = catchingUp && incoming.getAttribute('data-case-editing') !== 'true';
        var keepSections = commitLanded || commitRefused || catchingUp;
        // A redraw the operator did not ask for keeps what they have open.
        var held = keepSections ? openWork() : null;
        var filesFocus = null;
        // The section a head Edit was pressed on keeps its place; any other
        // swap keeps the section at the reading line.
        var saved = preferred || anchor();
        if (commitLanded) {
            var newLease = incoming.querySelector('[name="editLeaseToken"]');
            Array.prototype.forEach.call(document.querySelectorAll('form'), function (form) {
                // A Case's own forms name the version expectedVersion; the
                // Glass's and report forms name it expectedCaseVersion.
                var version = form.querySelector('[name="expectedVersion"], [name="expectedCaseVersion"]');
                var lease = form.querySelector('[name="editLeaseToken"]');
                if (lease && newLease && lease.value === command.editLeaseToken
                    && (!version || version.value === command.expectedVersion)) {
                    lease.value = newLease.value;
                    if (version) { version.value = incomingVersion; }
                }
            });
            carryForward(parsed, command);
            markSent(command.sent);
            if (command.wording && command.wording.panel.isConnected) {
                command.wording.panel.pegasusWording.landed(command.wording.state);
            }
            // The staged crops and rotations this commit carried are recorded
            // now: Files is drawn afresh from the response, with what the
            // operator has open in it carried across. One staged since the
            // commit was sent wrote the preparation fields anew: they stay,
            // on the preparation versions the response's tiles now hold, and
            // the next commit carries them. A commit that carried none leaves
            // what is staged alone.
            var form = caseForm();
            var staged = form ? Array.prototype.slice.call(form.querySelectorAll('[data-preparation-hidden]')) : [];
            var sentStaged = (command.sent || []).filter(function (state) { return staged.indexOf(state.control) >= 0; }).length;
            var carriedStaged = (command.sent || []).some(function (state) {
                return state.control.hasAttribute && state.control.hasAttribute('data-preparation-hidden');
            });
            if (form && carriedStaged) {
                var nextFiles = parsed.getElementById('section-files');
                if (sentStaged < staged.length) {
                    if (nextFiles && window.pegasusCasePreparation && window.pegasusCasePreparation.adopt) {
                        Array.prototype.forEach.call(nextFiles.querySelectorAll('[data-preparation-card]'), function (tile) {
                            window.pegasusCasePreparation.adopt(tile.getAttribute('data-preparation-occurrence'), tile);
                        });
                    }
                } else {
                    form.__pegasusPreparationStaged = null;
                    staged.forEach(function (input) { input.remove(); });
                    var files = sectionFor('files');
                    if (files && nextFiles) {
                        filesFocus = focusedControl();
                        files.replaceWith(nextFiles);
                        bindMounted(nextFiles);
                    }
                }
            }
        }
        // A refused commit drew the Case again with a fresh operation key and
        // its current version. The typed value stays for another go, and that
        // go carries the new authority: not a key the Case has already
        // applied, nor a version it has moved past.
        if (commitRefused) { carryForward(parsed); }
        var openDialog = document.querySelector('[data-case-dialogs] [data-dialog]:not([hidden])');
        swapRoots.forEach(function (selector) {
            if (keepSections && (selector === '#case-main' || selector === '[data-case-viewer-host]')) { return; }
            if (commitRefused && selector !== '[data-case-notices]' && selector !== '[data-case-aside]') { return; }
            // A dialog the operator has open stays open across a commit or a
            // catch up; its forms already carry the new authority.
            if ((commitLanded || catchingUp) && selector === '[data-case-dialogs]' && openDialog) { return; }
            var current = document.querySelector(selector);
            var next = parsed.querySelector(selector);
            if (!current || !next) {
                return;
            }
            current.querySelectorAll('[data-dialog]:not([hidden])').forEach(function (dialog) {
                if (typeof dialog.pegasusClose === 'function') {
                    dialog.pegasusClose();
                }
            });
            // A commit's answer does not redraw the Send report dialog (its
            // reads are the page's), so the dialog the page has stays across
            // the swap; the commit above already gave its form the new lease
            // and version (v48).
            if (keepSections && selector === '[data-case-dialogs]') {
                current.querySelectorAll('[data-dialog][data-dialog-carry]').forEach(function (dialog) {
                    if (!next.querySelector('[data-dialog="' + dialog.getAttribute('data-dialog') + '"]')) {
                        next.appendChild(dialog);
                    }
                });
            }
            current.replaceWith(next);
        });
        if (commitLanded) {
            // The ribbon's status word says it; the notice would say it again.
            var confirmation = document.querySelector('[data-case-notices] [data-confirmation]');
            if (confirmation) { confirmation.remove(); }
        }
        var lazyRedrawn = [];
        if (catchingUp && !editingEnded) {
            // Each section that holds nothing unsent is drawn as the Case now
            // stands. A nested section moves with its parent; one under a
            // parent that stays is weighed on its own.
            Array.prototype.forEach.call(parsed.querySelectorAll('#case-main .record-section[id]'), function (next) {
                if (document.contains(next)) { return; }
                if (afterSave && next.hasAttribute('data-lazy')) { return; }
                var current = document.getElementById(next.id);
                if (!current || !main.contains(current) || holdsUnsent(current)) { return; }
                var part = sectionPart(current);
                if (part.some(function (element) {
                    return element.matches('[data-dialog]:not([hidden])') || element.querySelector('[data-dialog]:not([hidden])');
                })) { return; }
                var incomingPart = sectionPart(next);
                part.slice(1).forEach(function (dialog) { dialog.remove(); });
                current.replaceWith.apply(current, incomingPart);
                if (next.hasAttribute('data-lazy')) { lazyRedrawn.push(next); }
            });
            // The forms kept as the operator has them, the Save form among
            // them, take the Case's current authority.
            var currentLease = incoming.querySelector('[name="editLeaseToken"]');
            if (currentLease) {
                Array.prototype.forEach.call(document.querySelectorAll('form'), function (form) {
                    var lease = form.querySelector('[name="editLeaseToken"]');
                    var version = form.querySelector('[name="expectedVersion"], [name="expectedCaseVersion"]');
                    if (!lease) { return; }
                    lease.value = currentLease.value;
                    if (version) { version.value = incomingVersion; }
                });
            }
            carryForward(parsed);
            // Wording the Case refused while its report was not ready is
            // offered again by the page once the Case as it now stands draws
            // its wording blocks, which it does only when the report can be
            // put together. The commit carries what the Engineer
            // wrote and nothing the page merely still shows.
            var keptWording = record.querySelector('[data-report-wording]');
            if (keptWording && keptWording.pegasusWording
                && parsed.querySelector('[data-report-wording] [data-wording-row]')
                && keptWording.pegasusWording.offerAgain()) {
                commitPending = true;
            }
        }
        (commitRefused ? [] : ['class', 'data-case-version', 'data-case-editing', 'data-section-current', 'data-case-view']).forEach(function (name) {
            var value = incoming.getAttribute(name);
            if (value === null) { record.removeAttribute(name); } else { record.setAttribute(name, value); }
        });
        main = document.getElementById('case-main');
        // Dialogs first so the openers in the swapped roots find them.
        ['[data-case-dialogs]', '[data-case-viewer-host]', '[data-case-notices]', '[data-case-ribbon-facts]', '[data-case-ribbon-actions]', '#case-main', '[data-case-aside]'].forEach(function (selector) {
            var root = document.querySelector(selector);
            if (root) { bindMounted(root); }
        });
        putOpenWorkBack(held);
        refocus(filesFocus);
        // A section that was loaded is loaded again as the Case now stands.
        lazyRedrawn.forEach(function (placeholder) { mount(placeholder); });
        if (catchingUp && !editingEnded) {
            spy();
        }
        updateSectionFields();
        measure();
        // A section redrawn above the reading line may have grown or shrunk;
        // the section at the reading line stays where it was on the screen.
        // A landed commit's swap of the notices and ribbon can grow or shrink
        // what stands above the reading line too (v36 item T).
        if (!keepSections || (catchingUp && !editingEnded) || commitLanded) { keep(saved); }
        // The whole record drawn afresh leaves no section to follow a save.
        if (!keepSections) { redrawWanted = false; }
        if (commitLanded) {
            setCommitStatus('saved', clockNow());
            // The sections showing what the save changed follow it.
            redrawWanted = true;
            // Past the commit's own version: system work landed alongside it.
            if (Number(incomingVersion) !== Number(command.expectedVersion) + 1) { catchUpWanted = true; }
        } else if (commitRefused) {
            var refusal = document.querySelector('[data-case-notices] [role="alert"]');
            setCommitStatus('refused', refusal ? refusal.textContent.trim() : 'The change was not saved.');
            // The refusal the wording panel names: this wording is left out
            // of the saves that follow until the Engineer changes it.
            var wordingRefusal = command.wording ? command.wording.panel.getAttribute('data-wording-refusal') : null;
            if (wordingRefusal && refusal && refusal.textContent.indexOf(wordingRefusal) >= 0) {
                command.wording.panel.pegasusWording.refused(command.wording.state);
            }
            abandonWaiters();
            // The refusal drew only the notices and the aside: the rest of
            // the Case, and the ribbon's authority, catch up next.
            catchUpWanted = true;
        } else if (incoming.getAttribute('data-case-editing') !== 'true') {
            setCommitStatus(null);
        }
        bindHeartbeat();
        bindEditWatch();
        bindEditControls();
        if (!keepSections) {
            mountApproaching();
            spy();
        }
        announceNotices();
        document.dispatchEvent(new CustomEvent('pegasus:case-swapped'));
        return true;
    }

    function samePage(url) {
        try {
            var target = new URL(url, window.location.href);
            return target.pathname.replace(/\/+$/, '') === window.location.pathname.replace(/\/+$/, '');
        } catch (_) {
            return false;
        }
    }
    // A section and the dialogs drawn after it, which a redraw moves together.
    function sectionPart(section) {
        var part = [section];
        for (var next = section.nextElementSibling; next && next.hasAttribute('data-dialog'); next = next.nextElementSibling) {
            part.push(next);
        }
        return part;
    }
    // Choosing a repair spec (a spec tab, New repair spec, Compare's From and
    // To) changes only what the Repair Spec section draws: the section and
    // the dialogs drawn after it. Only those are fetched, as the Repair Spec
    // fragment the choice addresses (its query carried over, the lease this
    // page holds repeated in the header as a mounted body does), so nothing
    // above them moves, the page stays where it is and the server does not
    // read the rest of the Case. A choice that cannot be redrawn takes the
    // navigation it replaced.
    function showEstimate(href) {
        glassRefreshGeneration += 1;
        var headers = { 'Accept': 'text/html' };
        var lease = editLeaseToken();
        if (lease) { headers['X-Pegasus-Edit-Lease'] = lease; }
        return fetch(fragmentPath + new URL(href, window.location.href).search, {
            credentials: 'same-origin', cache: 'no-store', headers: headers
        }).then(function (response) {
            if (!response.ok || response.redirected || !(response.headers.get('Content-Type') || '').includes('text/html')) {
                throw new Error('section estimate: ' + response.status);
            }
            return response.text();
        }).then(function (html) {
            var section = sectionFor('estimate');
            var next = new DOMParser().parseFromString(html, 'text/html').getElementById('section-estimate');
            if (!section || !next) { throw new Error('section estimate: not returned'); }
            var incoming = sectionPart(next);
            sectionPart(section).slice(1).forEach(function (dialog) {
                if (!dialog.hidden && typeof dialog.pegasusClose === 'function') { dialog.pegasusClose(); }
                dialog.remove();
            });
            section.replaceWith.apply(section, incoming);
            bindMounted(main);
            measure();
            spy();
            window.history.replaceState(null, '', href);
        }).catch(function () {
            window.location.assign(href);
        });
    }

    // The shared Refresh control (site.js) marks itself busy on submit and
    // expects the navigation to end that. An intercepted refresh never
    // navigates, so every way out of one ends it here.
    function resetRefresh(form) {
        if (form.hasAttribute('data-refresh-form') && typeof window.pegasusResetRefresh === 'function') {
            window.pegasusResetRefresh(form);
        }
    }
    // An action answered in place never navigates, so it shows and ends its
    // own busy state (site.js pegasusBusy). A commit nobody pressed (an idle,
    // leaving a cell) has the ribbon's Saving word as its feedback; a button
    // that commits, such as Save wording to the bank, shows busy itself. A
    // Refresh has its own. An import is pressed on its picker.
    function busy(form, submitter) {
        if (!window.pegasusBusy || form.hasAttribute('data-refresh-form')
            || (!submitter && editorLabels[form.getAttribute('id')])) {
            return;
        }
        var control = submitter
            || (form.hasAttribute('data-estimate-import-form') ? form.querySelector('[data-estimate-import-picker]') : null);
        window.pegasusBusy.start(control, form);
    }
    // done: the action succeeded and the Case stayed on screen, so the pressed
    // button (or the one drawn in its place) shows its tick for a moment.
    function idle(form, done) {
        if (window.pegasusBusy) { window.pegasusBusy.end(form, done ? { done: true } : undefined); }
    }
    // A tag row (data-busy-solo) is busy and in flight on its own, beside the
    // other rows of its tile's one form; every other press holds its form.
    function holder(form, submitter) {
        return submitter && submitter.hasAttribute('data-busy-solo') ? submitter : form;
    }
    function submitInPlace(form, submitter) {
        // A section-head Edit keeps its own section where it is on screen.
        var editKey = submitter ? submitter.getAttribute('data-section-edit') : null;
        var editFocus = submitter ? submitter.getAttribute('data-edit-focus') : null;
        var editHost = editKey ? sectionFor(editKey) : null;
        var preferred = editHost ? { key: editKey, top: editHost.getBoundingClientRect().top } : null;
        var body = new FormData(form, submitter && submitter.name ? submitter : undefined);
        var wordingSent = withoutUnchangedWording(form, body);
        var isImport = form.hasAttribute('data-estimate-import-form');
        var command = editorLabels[form.getAttribute('id')] || isImport ? {
            editor: form.getAttribute('id'), operationKey: body.get('operationKey'),
            expectedVersion: body.get('expectedVersion'), editLeaseToken: body.get('editLeaseToken'),
            wording: wordingSent
        } : null;
        var isCommit = !!command && command.editor === 'case-edit-form'
            && record.getAttribute('data-case-editing') === 'true';
        if (isCommit) {
            commitInFlight = true;
            setCommitStatus('saving');
            // Wording left out of the commit was not sent, so a landed commit
            // does not mark it sent: its section still holds it, and no catch
            // up draws it away.
            command.sent = sendingState(form).filter(function (state) {
                return wordingSent || (state.control.name || '').indexOf('wordingEdits[') !== 0;
            });
            var estimateGrid = document.querySelector('[data-estimate-grid-body]');
            command.estimateRows = estimateGrid
                ? Array.prototype.slice.call(estimateGrid.querySelectorAll('tr[data-estimate-line]'))
                : [];
        }
        var done = false;
        var action = (submitter && submitter.getAttribute('formaction')) || form.getAttribute('action') || window.location.href;
        var method = ((submitter && submitter.getAttribute('formmethod')) || form.getAttribute('method') || 'get').toUpperCase();
        var pin = pinAct(form, body);
        var request = { method: method, credentials: 'same-origin', redirect: 'follow', headers: { 'X-Requested-With': 'fetch', 'Accept': 'text/html' } };
        if (method === 'GET') {
            var url = new URL(action, window.location.href);
            // A dialog the page was opened with (?dialog=tasks) is not carried into
            // an in-place read, as a catch up drops it; a form that names one sets it.
            url.searchParams.delete('dialog');
            new URLSearchParams(body).forEach(function (value, key) { url.searchParams.set(key, value); });
            action = url.toString();
            if (form.hasAttribute('data-estimate-compare-form')) {
                form.setAttribute('aria-busy', 'true');
                busy(form, submitter);
                return showEstimate(action).finally(function () {
                    form.removeAttribute('aria-busy');
                    form.removeAttribute('data-inplace-submitting');
                    idle(form);
                    submitting = false;
                    settleQueue();
                });
            }
        } else {
            request.body = body;
        }
        form.setAttribute('aria-busy', 'true');
        var importSection = isImport ? form.closest('[data-estimate-drop-target]') : null;
        var importStatus = isImport ? form.querySelector('[data-estimate-import-status]') : null;
        if (isImport && importSection) {
            importSection.setAttribute('data-estimate-importing', 'true');
            importSection.classList.add('is-import-unavailable');
            if (importStatus) {
                importStatus.hidden = false;
                importStatus.textContent = importStatus.dataset.importingText || 'Importing estimate…';
            }
        }
        return fetch(action, request).then(function (response) {
            var landed = response.url || action;
            if (!samePage(landed)) {
                if (commitPending || commitTimer !== null) { throw new Error('The action left the Case before its result was confirmed.'); }
                window.location.assign(landed);
                return null;
            }
            if (response.status === 403 || response.status === 404) {
                throw new Error('The action is unavailable or no longer permitted.');
            }
            if (!response.ok) { throw new Error('The server could not confirm the action.'); }
            return response.text();
        }).then(function (html) {
            if (html === null) {
                return;
            }
            var drawn = pin
                ? swap(html, command, preferred, { takeConfirmation: function (words) { pin.words = words; } })
                : swap(html, command, preferred);
            if (!drawn) {
                throw new Error('The server did not return the Case.');
            }
            done = true;
            if (pin) { pinLanded(pin); }
            if (editKey && editFocus) { focusControl(editKey, editFocus); }
            if (form.hasAttribute('data-glass-close-form')) { return refreshGlassControls(); }
        }).catch(function (error) {
            done = false;
            var failure = isImport
                ? error.message + ' Import completion was not confirmed. Reload the Case before retrying. If the source was already stored, it will be reused.'
                : isCommit
                    ? error.message + ' Your last change was not saved; it is still on the page.'
                    : error.message + ' Your last change is still on the page.';
            if (isCommit) {
                setCommitStatus('refused', error.message);
                abandonWaiters();
                // Whether it landed or not, the page reads the Case's
                // authority again; the change stays on the page unsent.
                catchUpWanted = true;
            }
            showActionError(failure);
        }).finally(function () {
            form.removeAttribute('aria-busy');
            holder(form, submitter).removeAttribute('data-inplace-submitting');
            // Every pin form shares one action, so a done tick would be drawn on
            // another note's pin: its toast says it instead.
            idle(holder(form, submitter), done && !pin);
            resetRefresh(form);
            if (importSection && importSection.isConnected) {
                importSection.removeAttribute('data-estimate-importing');
                importSection.classList.remove('is-import-unavailable');
            }
            if (importStatus && importStatus.isConnected) {
                importStatus.hidden = true;
                importStatus.textContent = '';
            }
            if (isCommit) { commitInFlight = false; }
            submitting = false;
            settleQueue();
        });
    }
    function showActionError(message) {
        var notices = document.querySelector('[data-case-notices]');
        if (!notices) { return; }
        var error = notices.querySelector('[data-inplace-error]');
        if (!error) {
            error = document.createElement('p');
            error.setAttribute('data-inplace-error', '');
            error.setAttribute('role', 'alert');
            notices.appendChild(error);
        }
        error.textContent = message;
        if (typeof window.pegasusToast === 'function') {
            window.pegasusToast(message, 'danger');
        }
    }

    // A document action posts at once. What the action changed is drawn
    // again: the image's tile (or every tag picker, for a new tag), the
    // notices and the aside. A tag or In report can clear a report blocker,
    // so the other sections then follow it as they follow a save, Files and
    // Notes staying as loaded. A tag moves the Case version and the edit
    // lease, so the new pair is carried into every form that held the old
    // one, the Save form included: the next commit still carries the Case's
    // authority.
    function submitDocumentAction(form, submitter) {
        var body = new FormData(form, submitter && submitter.name ? submitter : undefined);
        var previousLease = body.get('editLeaseToken');
        var previousVersion = record.getAttribute('data-case-version');
        var changesTile = body.has('occurrenceId');
        var tile = form.closest('[data-image-tile]');
        var tileId = tile ? tile.getAttribute('data-image-tile') : null;
        var toReport = form.hasAttribute('data-image-in-report-form');
        form.setAttribute('aria-busy', 'true');
        var done = false;
        var action = (submitter && submitter.getAttribute('formaction')) || form.getAttribute('action') || window.location.href;
        return fetch(action, {
            method: 'POST', body: body, credentials: 'same-origin', redirect: 'follow',
            headers: { 'X-Requested-With': 'fetch', 'Accept': 'text/html' }
        }).then(function (response) {
            if (!samePage(response.url || action)) {
                throw new Error('The action left the Case before its result was confirmed.');
            }
            if (response.status === 403 || response.status === 404) {
                throw new Error('The action is unavailable or no longer permitted.');
            }
            if (!response.ok) { throw new Error('The server could not confirm the action.'); }
            return response.text();
        }).then(function (html) {
            var parsed = new DOMParser().parseFromString(html, 'text/html');
            var incoming = parsed.querySelector('[data-case-record]');
            if (!incoming) { throw new Error('The server did not return the Case.'); }
            carryAuthority(incoming, previousLease, previousVersion);
            ['[data-case-notices]', '[data-case-aside]'].forEach(function (selector) {
                var current = document.querySelector(selector);
                var next = parsed.querySelector(selector);
                if (current && next) { current.replaceWith(next); bindMounted(next); }
            });
            if (tileId) {
                if (changesTile) { redrawImageTile(parsed, tileId, toReport); } else { redrawTagPickers(parsed, tileId); }
            }
            // The Report's head and every section reading the image follow
            // once nothing waits, as after a save.
            if (changesTile && incoming.getAttribute('data-case-editing') === 'true') { redrawWanted = true; }
            announceNotices();
            done = true;
        }).catch(function (error) {
            done = false;
            showActionError(error.message + ' Your last change is still on the page.');
        }).finally(function () {
            form.removeAttribute('aria-busy');
            holder(form, submitter).removeAttribute('data-inplace-submitting');
            idle(holder(form, submitter), done);
            submitting = false;
            settleQueue();
        });
    }
    // Moves every form that held the lease the action consumed onto the one it
    // reclaimed, with the Case version beside it. A response that is no longer
    // editing means the session ended: the changes stay on screen unsaved.
    function carryAuthority(incoming, previousLease, previousVersion) {
        var nextLease = incoming.querySelector('[name="editLeaseToken"]');
        var nextVersion = incoming.getAttribute('data-case-version');
        if (incoming.getAttribute('data-case-editing') !== 'true' || !nextLease) {
            showActionError('The action was applied, but editing has ended. Reload the Case to carry on.');
            return;
        }
        if (nextLease.value === previousLease) { return; }
        Array.prototype.forEach.call(document.querySelectorAll('input[name="editLeaseToken"]'), function (lease) {
            if (lease.value !== previousLease) { return; }
            lease.value = nextLease.value;
            var owner = lease.form || lease.closest('form');
            if (!owner) { return; }
            Array.prototype.forEach.call(owner.elements, function (element) {
                if (element.name === 'expectedVersion' && element.value === previousVersion) { element.value = nextVersion; }
            });
        });
        if (nextVersion !== null) { record.setAttribute('data-case-version', nextVersion); }
    }
    // A tag or In report can move every image's place (operator, 7 October
    // 2026), so the whole grid is drawn again in the order and with the
    // places the server now holds; staged rotation and crop stay on the form.
    // A Case with photo links draws its images as the links' story,
    // one [data-image-story] block in place of the one grid; the
    // whole block is drawn again, as the grid is.
    function redrawImageTile(parsed, id, focusInReport) {
        var current = document.querySelector('[data-image-tile="' + id + '"]');
        var story = current ? current.closest('[data-image-story]') : null;
        var grid = story || (current ? current.closest('[data-image-grid]') : null);
        var nextGrid = parsed.querySelector(story ? '[data-image-story]' : '[data-image-grid]');
        if (!grid || !nextGrid || !nextGrid.querySelector('[data-image-tile="' + id + '"]')) { return; }
        if (window.pegasusCasePreparation && window.pegasusCasePreparation.adopt) {
            Array.prototype.forEach.call(nextGrid.querySelectorAll('[data-preparation-card]'), function (tile) {
                window.pegasusCasePreparation.adopt(tile.getAttribute('data-preparation-occurrence'), tile);
            });
        }
        grid.replaceWith(nextGrid);
        bindMounted(nextGrid.parentElement);
        var count = document.querySelector('[data-image-report-count]');
        var nextCount = parsed.querySelector('[data-image-report-count]');
        if (count && nextCount) { count.textContent = nextCount.textContent; }
        var next = nextGrid.querySelector('[data-image-tile="' + id + '"]');
        var target = next && next.querySelector(focusInReport ? '[data-image-in-report]' : 'details.tag-picker > summary');
        if (target) { target.focus(); }
    }
    // A new tag joins the vocabulary every picker offers. The picker it was
    // made in stays open, so the tag is there to apply.
    function redrawTagPickers(parsed, id) {
        Array.prototype.forEach.call(document.querySelectorAll('[data-image-tile]'), function (tile) {
            var tileKey = tile.getAttribute('data-image-tile');
            var picker = tile.querySelector('details.tag-picker');
            var next = parsed.querySelector('[data-image-tile="' + tileKey + '"] details.tag-picker');
            if (!picker || !next) { return; }
            if (tileKey === id) { next.setAttribute('open', ''); }
            picker.replaceWith(next);
        });
        bindMounted(main);
        var name = document.querySelector('[data-image-tile="' + id + '"] .tag-picker-new input[name="name"]');
        if (name) { name.focus(); }
    }

    var estimateDragResetters = new WeakMap();
    function bindEstimateImport(root) {
        if (!window.pegasusEstimateImportGlobalBound) {
            window.pegasusEstimateImportGlobalBound = true;
            var clearEstimateDragStates = function () {
                document.querySelectorAll('[data-estimate-drop-target][data-estimate-dragging="true"]').forEach(function (section) {
                    var clearDrag = estimateDragResetters.get(section);
                    if (clearDrag) { clearDrag(); }
                });
            };
            var preventOutsideFileNavigation = function (event) {
                var transfer = event.dataTransfer;
                if (!transfer || Array.prototype.slice.call(transfer.types || []).indexOf('Files') < 0) { return; }
                var target = event.target;
                if (target && target.nodeType !== 1) { target = target.parentElement; }
                if (target && target.closest && target.closest('[data-estimate-drop-target]')) { return; }
                event.preventDefault();
            };
            window.addEventListener('dragend', clearEstimateDragStates, true);
            window.addEventListener('blur', clearEstimateDragStates);
            window.addEventListener('dragover', preventOutsideFileNavigation, true);
            window.addEventListener('drop', preventOutsideFileNavigation, true);
        }
        var sections = [];
        if (root.matches && root.matches('[data-estimate-drop-target]')) { sections.push(root); }
        sections = sections.concat(Array.prototype.slice.call(root.querySelectorAll('[data-estimate-drop-target]')));
        sections.forEach(function (section) {
            if (section.dataset.estimateImportBound === 'true') { return; }
            var form = section.querySelector('form[data-estimate-import-form]');
            var input = form && form.querySelector('input[type="file"][name="estimateFile"]');
            var fallback = form && form.querySelector('[data-estimate-import-fallback]');
            var picker = form && form.querySelector('[data-estimate-import-picker]');
            var overlay = section.querySelector('[data-estimate-import-overlay]');
            if (!form || !input || !fallback || !picker || !overlay) { return; }

            section.dataset.estimateImportBound = 'true';
            fallback.hidden = true;
            picker.hidden = false;
            var depth = 0;
            var maxBytes = Number(form.dataset.estimateImportMaxBytes);
            var validExtensions = String(form.dataset.estimateImportExtensions || '')
                .toLowerCase().split(',').filter(Boolean);
            var importMessage = function (name, fallback) {
                return form.dataset['estimateImport' + name] || fallback;
            };
            var isFileDrag = function (event) {
                return Boolean(event.dataTransfer)
                    && Array.prototype.slice.call(event.dataTransfer.types || []).indexOf('Files') >= 0;
            };
            // The frame's submit queue lets an import follow a commit; an
            // import or another action already on its way refuses it.
            function canAccept() {
                return !(submitting && !commitInFlight) && form.dataset.inplaceSubmitting !== 'true';
            }
            function clearDrag() {
                depth = 0;
                section.classList.remove('is-dragover', 'is-import-unavailable');
                section.removeAttribute('data-estimate-dragging');
                overlay.hidden = true;
                overlay.setAttribute('aria-hidden', 'true');
            }
            estimateDragResetters.set(section, clearDrag);
            function showDrag(unavailable) {
                section.classList.add('is-dragover');
                section.classList.toggle('is-import-unavailable', unavailable);
                section.setAttribute('data-estimate-dragging', 'true');
                overlay.hidden = false;
                overlay.setAttribute('aria-hidden', 'false');
            }
            function validate(files) {
                if (!files || files.length !== 1) {
                    return importMessage('OneFile', 'Choose exactly one estimate file.');
                }
                var file = files[0];
                if (!file || file.size <= 0) { return importMessage('NonEmpty', 'Choose a non-empty estimate file.'); }
                if (file.size > maxBytes) { return importMessage('TooLarge', 'Choose an estimate file within the size limit.'); }
                var name = String(file.name || '').toLowerCase();
                if (!validExtensions.some(function (extension) { return name.endsWith(extension); })) {
                    return importMessage('Unsupported', 'Choose a PDF, XML or JSON estimate file.');
                }
                return null;
            }
            function submitSelectedFile() {
                var files = input.files ? Array.prototype.slice.call(input.files) : [];
                var error = validate(files);
                if (error) {
                    input.value = '';
                    showActionError(error);
                    return;
                }
                if (!canAccept()) {
                    input.value = '';
                    showActionError(importMessage('Busy', 'Wait for the current Case action to finish before importing an estimate.'));
                    return;
                }
                form.requestSubmit();
            }

            picker.addEventListener('click', function () {
                if (!canAccept()) { return; }
                input.click();
            });
            input.addEventListener('change', submitSelectedFile);
            section.addEventListener('dragenter', function (event) {
                if (!isFileDrag(event)) { return; }
                event.preventDefault();
                depth += 1;
                showDrag(!canAccept());
            });
            section.addEventListener('dragover', function (event) {
                if (!isFileDrag(event)) { return; }
                event.preventDefault();
                event.dataTransfer.dropEffect = canAccept() ? 'copy' : 'none';
                showDrag(!canAccept());
            });
            section.addEventListener('dragleave', function (event) {
                depth = Math.max(0, depth - 1);
                if (depth === 0) { clearDrag(); }
            });
            section.addEventListener('dragend', clearDrag);
            section.addEventListener('drop', function (event) {
                var fileDrag = isFileDrag(event);
                clearDrag();
                if (!fileDrag) { return; }
                event.preventDefault();
                event.stopPropagation();
                var files = event.dataTransfer && event.dataTransfer.files
                    ? Array.prototype.slice.call(event.dataTransfer.files) : [];
                var error = validate(files);
                if (error) { showActionError(error); return; }
                if (!canAccept()) {
                    showActionError(importMessage('Busy', 'Wait for the current Case action to finish before importing an estimate.'));
                    return;
                }
                input.files = event.dataTransfer.files;
                input.dispatchEvent(new Event('change', { bubbles: true }));
            });
        });
    }
    (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bindEstimateImport);

    // Case alerts are shown again before the report is generated or sent
    // (operator, 4 December 2026). The browser asks; the server records nothing
    // and refuses nothing. The alerts are read at the press, so one raised since
    // the page was drawn is shown. With none to show, or a read that fails or
    // outlasts its limit, the press goes straight on, because the check never
    // blocks; a read that outlasts it is abandoned, so a later press reads
    // afresh. Go back, and any other way
    // the check closes, a redraw included, is going back. opening runs just
    // before the check is shown, for a press that shows itself busy.
    var ALERT_READ_LIMIT_MS = 5000;
    var checkingAlerts = false;
    function checkAlerts(words, invoker, goOn, goBack, opening) {
        var dialog = document.querySelector('[data-dialog="case-alert-check-dialog"]');
        if (!dialog || typeof dialog.pegasusLoad !== 'function') { goOn(); return; }
        if (checkingAlerts) { goBack(); return; }
        checkingAlerts = true;
        dialog.setAttribute('data-dialog-fragment', fragmentPath + '?section=alert-check');
        var answered = false;
        // The first of the answer, the failure and the limit decides the press.
        function decides() {
            if (answered) { return false; }
            answered = true;
            window.clearTimeout(limit);
            checkingAlerts = false;
            return true;
        }
        var limit = window.setTimeout(function () {
            if (!decides()) { return; }
            dialog.pegasusAbandonLoad();
            goOn();
        }, ALERT_READ_LIMIT_MS);
        dialog.pegasusLoad().then(function () {
            if (!decides()) { return; }
            // The dialogs were drawn afresh while the alerts were read: ask again.
            if (!dialog.isConnected) { checkAlerts(words, invoker, goOn, goBack, opening); return; }
            var go = dialog.querySelector('[data-alert-check-go]');
            if (!go) { goOn(); return; }
            go.textContent = words;
            var going = false;
            function closed() {
                dialog.removeEventListener('pegasus:dialog-close', closed);
                if (going) { goOn(); } else { goBack(); }
            }
            dialog.addEventListener('pegasus:dialog-close', closed);
            go.addEventListener('click', function () {
                going = true;
                dialog.pegasusClose();
            }, { once: true });
            if (opening) { opening(); }
            dialog.pegasusOpen(invoker);
        }, function () {
            if (decides()) { goOn(); }
        });
    }
    // Send report is checked before the e-mail is composed. The press is taken
    // before the composer's own opener hears it; going on opens the composer
    // from the button first pressed, so focus returns there. A refused send
    // reopens the composer with no press, and is not asked about again.
    document.addEventListener('click', function (event) {
        var opener = event.target instanceof Element
            ? event.target.closest('[data-alert-check][data-dialog-open="case-send-report-dialog"]') : null;
        if (!opener) { return; }
        var composer = document.querySelector('[data-dialog="case-send-report-dialog"]');
        if (!composer || typeof composer.pegasusOpen !== 'function') { return; }
        event.preventDefault();
        event.stopPropagation();
        if (checkingAlerts) { return; }
        checkAlerts(opener.getAttribute('data-alert-check'), opener, function () {
            // A redraw while the check stood may have drawn the composer again.
            var current = document.querySelector('[data-dialog="case-send-report-dialog"]');
            if (current && typeof current.pegasusOpen === 'function') { current.pegasusOpen(opener); }
        }, function () { });
    }, true);

    // ---- pinned notes (v60): the pin is the button ----------------------
    // A pin or unpin is said once, by a toast; the notice the server draws
    // stays only for a page without script. Unpinning offers Undo, which pins
    // the note again. A redraw replaces the control pressed, so a keyboard
    // press is given somewhere known to land.
    var PIN_GUARD_MS = 1000;
    var pinByKeyboard = false;
    var cardGuardUntil = 0;
    var openPins = {};
    // The card's list closes up after an unpin, bringing the next note's pin
    // under the pointer: for a moment a further mouse press does nothing, so a
    // double click cannot unpin two notes.
    document.addEventListener('click', function (event) {
        var button = event.target instanceof Element ? event.target.closest('[data-pin-form] button') : null;
        if (!button) { return; }
        if (button.form.getAttribute('data-pin-form') === 'card' && event.detail !== 0 && Date.now() < cardGuardUntil) {
            event.preventDefault();
            event.stopPropagation();
            return;
        }
        pinByKeyboard = event.detail === 0;
    }, true);
    function pinAct(form, body) {
        var from = form.getAttribute('data-pin-form');
        if (!from) { return null; }
        var scroller = document.querySelector('[data-case-aside] [data-pins-scroll]');
        var fields = {};
        ['noteId', 'view', 'section', '__RequestVerificationToken'].forEach(function (name) {
            if (body.has(name)) { fields[name] = body.get(name); }
        });
        return {
            from: from,
            fields: fields,
            pinned: body.get('pinned') === 'true',
            keyboard: pinByKeyboard,
            action: form.getAttribute('action'),
            undoKey: form.getAttribute('data-undo-key'),
            undoLabel: form.getAttribute('data-undo-label'),
            scroll: scroller ? scroller.scrollTop : 0,
            words: null
        };
    }
    function pinControl(from, noteId) {
        return document.querySelector((from === 'card' ? '[data-unpin-aside-note="' : '[data-pin-note="') + noteId + '"]');
    }
    function pinLanded(act) {
        var scroller = document.querySelector('[data-case-aside] [data-pins-scroll]');
        if (scroller) { scroller.scrollTop = act.scroll; }
        // A refused pin carries no confirmation; its refusal is already said.
        if (!act.words) { return; }
        var control = pinControl(act.from, act.fields.noteId);
        if (act.pinned) {
            if (typeof window.pegasusToast === 'function') { window.pegasusToast(act.words); }
            if (act.keyboard && control) { control.focus({ preventScroll: act.from === 'row' }); }
            return;
        }
        if (act.from === 'card') { cardGuardUntil = Date.now() + PIN_GUARD_MS; }
        var undo = window.pegasusUndoToast(act.words, act.undoLabel,
            function (byKeyboard) { pinAgain(act, byKeyboard); }, { waitsWhileHeld: true });
        // On a Notes row the same button now reverses the act; from the card the
        // note has gone, so the focus goes to Undo.
        var next = act.from === 'row' ? control : undo;
        if (act.keyboard && next) { next.focus({ preventScroll: true }); }
    }
    // Undo pins the note again, as any pin does, so it goes to the top of the
    // list. The form it came from has been drawn away: this one posts the same
    // way, with the key the server gave it for the purpose.
    function pinAgain(act, byKeyboard) {
        var form = document.createElement('form');
        form.method = 'post';
        form.setAttribute('action', act.action);
        form.setAttribute('data-pin-form', act.from);
        form.hidden = true;
        var fields = { pinned: 'true', operationKey: act.undoKey };
        Object.keys(act.fields).forEach(function (name) { fields[name] = act.fields[name]; });
        Object.keys(fields).forEach(function (name) {
            var input = document.createElement('input');
            input.type = 'hidden';
            input.name = name;
            input.value = fields[name];
            form.appendChild(input);
        });
        record.appendChild(form);
        document.addEventListener('pegasus:case-swapped', function () { form.remove(); }, { once: true });
        pinByKeyboard = byKeyboard;
        form.requestSubmit();
    }
    // A long pinned note is cut and offers Show more, only where the cut hides
    // something. Without script the whole note reads.
    function clampPins(root) {
        Array.prototype.forEach.call(root.querySelectorAll('[data-pin-text]'), function (text) {
            var more = text.parentElement.querySelector('[data-pin-more]');
            var open = openPins[more.getAttribute('data-pin-more')] === true;
            text.classList.toggle('is-clamped', !open);
            more.textContent = more.getAttribute(open ? 'data-less' : 'data-more');
            more.setAttribute('aria-expanded', open ? 'true' : 'false');
            more.hidden = !open && text.scrollHeight <= text.clientHeight + 1;
        });
    }
    document.addEventListener('click', function (event) {
        var more = event.target instanceof Element ? event.target.closest('[data-pin-more]') : null;
        if (!more) { return; }
        var key = more.getAttribute('data-pin-more');
        openPins[key] = openPins[key] !== true;
        clampPins(more.closest('li').parentElement);
    });
    (window.pegasusMountBinders = window.pegasusMountBinders || []).push(clampPins);
    clampPins(record);
    window.addEventListener('resize', function () { clampPins(record); });
    // The self-hosted face arrives after the first layout; the cut is measured again.
    if (document.fonts && document.fonts.ready) { document.fonts.ready.then(function () { clampPins(record); }); }

    function inPlace(form) {
        if (form.hasAttribute('target') || form.hasAttribute('data-no-inplace') || form.hasAttribute('data-case-heartbeat')) {
            return false;
        }
        if (form.hasAttribute('data-glass-window')) {
            return false;
        }
        var dialogs = document.querySelector('[data-case-dialogs]');
        return record.contains(form) || (dialogs && dialogs.contains(form));
    }

    document.addEventListener('submit', function (event) {
        var form = event.target;
        if (!(form instanceof HTMLFormElement) || !inPlace(form)) {
            return;
        }
        var submitter = event.submitter;
        if (submitter && (submitter.hasAttribute('formtarget') || submitter.hasAttribute('data-no-inplace'))) {
            return;
        }
        event.preventDefault();
        var isCommit = !!editorLabels[form.getAttribute('id')];
        if (holder(form, submitter).dataset.inplaceSubmitting === 'true') {
            return;
        }
        var name = submitter ? submitter.name : '';
        var value = submitter ? submitter.value : '';
        var formaction = submitter ? submitter.getAttribute('formaction') : null;
        // A refused commit drops what waited on it; the press is idle again.
        function abandon() { idle(holder(form, submitter)); resetRefresh(form); }
        var alertsChecked = false;
        function proceed() {
            // A form that waited on a commit is found again: the ribbon's and
            // the dialogs' forms are drawn afresh with the Case's new authority.
            var next = refind(form);
            if (!next) { idle(holder(form, submitter)); return; }
            var button = submitter && next !== form ? Array.prototype.find.call(next.elements, function (element) {
                return element.type === 'submit' && element.name === name && element.value === value
                    && element.getAttribute('formaction') === formaction;
            }) || null : submitter;
            // A tag row whose tag the redraw changed has no row to press: the
            // press is idle again, and nothing is posted without its tag.
            if (!button && submitter && submitter.hasAttribute('data-busy-solo')) { idle(submitter); return; }
            var held = holder(next, button);
            if (held.dataset.inplaceSubmitting === 'true') { idle(holder(form, submitter)); return; }
            // Waiters run together once the queue empties; the first to post
            // holds it, and the next follows that post.
            if (submitting) { commitWaiters.push({ run: proceed, abandon: abandon }); return; }
            // Generate report asks about the Case's alerts once any change not
            // yet sent has landed and before anything of its own is posted, so
            // going back leaves nothing generated.
            if (!alertsChecked && next.hasAttribute('data-alert-check')) {
                checkAlerts(next.getAttribute('data-alert-check'), button,
                    // Behind any change made while the alerts were read.
                    function () { alertsChecked = true; afterCommit(proceed, abandon); },
                    abandon,
                    function () { idle(holder(form, submitter)); idle(held); });
                return;
            }
            submitting = true;
            held.dataset.inplaceSubmitting = 'true';
            // The press shows at once, even while it waits behind a commit;
            // a form drawn afresh in the meantime takes the state over.
            if (held !== holder(form, submitter)) { idle(holder(form, submitter)); }
            busy(next, button);
            // A document action (tag, untag, new tag, In report) while editing
            // is not an edit of the Case: it posts at once and redraws its own
            // tile, and the other sections follow it as they follow a save.
            if (next.hasAttribute('data-document-action') && record.getAttribute('data-case-editing') === 'true') {
                submitDocumentAction(next, button);
                return;
            }
            submitInPlace(next, button);
        }
        if (submitting) {
            // A commit behind a post in flight follows it, and so does an
            // action (Done, an import) pressed while a commit is on its way:
            // the press that left a cell is what started that commit. A
            // Refresh during a commit, and a second press of an action while
            // an action is in flight, are dropped; a Refresh already in
            // flight (F5 bypasses the disabled button) stays busy until its
            // own response lands.
            if (isCommit) { commitPending = true; }
            else if (commitInFlight && !form.hasAttribute('data-refresh-form')) { busy(form, submitter); afterCommit(proceed, abandon); }
            else { resetRefresh(form); }
            return;
        }
        // Every other post (an action, Done, a refresh) follows the change
        // not yet sent, so it reads the Case as the operator has it.
        if (isCommit) { proceed(); } else { busy(form, submitter); afterCommit(proceed, abandon); }
    });
    // A note's pin form drawn again may now ask the opposite: another person
    // pinned or unpinned the note meanwhile, or the card's form is gone and the
    // Notes row stands in. A press never becomes its reverse: it counts only on
    // a form still asking what was pressed.
    function refind(form) {
        if (form.isConnected) { return form; }
        var next = drawnAgain(form);
        if (next && form.hasAttribute('data-pin-form')
            && next.elements.namedItem('pinned').value !== form.elements.namedItem('pinned').value) { return null; }
        return next;
    }
    function drawnAgain(form) {
        var id = form.getAttribute('id');
        if (id && document.getElementById(id)) { return document.getElementById(id); }
        var action = form.getAttribute('action');
        // Every image tile's In report and tag forms, every task's Complete,
        // Cancel and Assign forms and every note's pin forms share their actions,
        // so the form found again names the same image, task or note: the first
        // match by action alone would act on another. The tag is the pressed button's value, which
        // proceed() finds again in the form.
        function names(candidate, field) {
            var own = form.elements.namedItem(field);
            var theirs = candidate.elements.namedItem(field);
            return !own || (theirs && theirs.value === own.value);
        }
        var dialogs = document.querySelector('[data-case-dialogs]');
        var candidates = Array.prototype.slice.call(record.querySelectorAll('form[action]'))
            .concat(dialogs ? Array.prototype.slice.call(dialogs.querySelectorAll('form[action]')) : []);
        return candidates.find(function (candidate) {
            return candidate.getAttribute('action') === action
                && names(candidate, 'occurrenceId')
                && names(candidate, 'taskId')
                && names(candidate, 'noteId');
        }) || null;
    }

    // The frame owns this shortcut even inside a field; site.js handles it on
    // other pages. It commits the Case form now, a composite's typing included.
    document.addEventListener('keydown', function (event) {
        if (!(event.ctrlKey || event.metaKey) || event.key.toLowerCase() !== 's') { return; }
        event.preventDefault();
        event.stopImmediatePropagation();
        commitNow(true);
    }, true);
    // Leaving the Case by a link ends edit mode: a change not yet
    // sent lands first, and the lease is released as the operator goes, so
    // the Case is free rather than held until its lease lapses. A link to
    // this same Case (a section, a view, one of its own pages) keeps editing.
    function leavesCase(link) {
        var beacon = record.querySelector('[data-case-release-beacon]');
        if (!beacon) {
            return false;
        }
        var url;
        try {
            url = new URL(link.href, window.location.href);
        } catch (error) {
            return false;
        }
        var caseId = (beacon.getAttribute('data-case-id') || '').toLowerCase();
        return url.origin !== window.location.origin
            || (url.pathname.toLowerCase().indexOf(caseId) === -1
                && (url.searchParams.get('id') || '').toLowerCase() !== caseId);
    }
    function releaseOnLeaving(link) {
        var beacon = record.querySelector('[data-case-release-beacon]');
        if (beacon && typeof navigator.sendBeacon === 'function' && leavesCase(link)) {
            stopEditWatch();
            navigator.sendBeacon(beacon.action, new FormData(beacon));
        }
    }
    document.addEventListener('click', function (event) {
        var link = event.target.closest('a[href]');
        if (!link || event.defaultPrevented || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey
            || link.hasAttribute('target') || link.hasAttribute('download') || link.hasAttribute('data-section-link')
            || link.getAttribute('data-section-jump') || link.hasAttribute('data-evidence-item')
            || link.getAttribute('href').startsWith('#')) { return; }
        if (link.matches('[data-estimate-tab], [data-estimate-new]')) {
            // A change not yet sent lands first, then the spec is redrawn.
            event.preventDefault();
            afterCommit(function () {
                submitting = true;
                showEstimate(link.href).finally(function () {
                    submitting = false;
                    settleQueue();
                });
            });
            return;
        }
        if (!queueBusy()) {
            releaseOnLeaving(link);
            return;
        }
        // A post in flight decides the lease itself, and a change not yet
        // sent lands first; then the lease goes with the operator.
        event.preventDefault();
        afterCommit(function () {
            releaseOnLeaving(link);
            window.location.assign(link.href);
        });
    });

    // Glass's controls are independent of the Case form and its authority.
    var glassRefreshGeneration = 0;
    var glassOpening = false;
    var glassWindow = null;
    var glassWindowWatch = null;
    var glassEditorWatch = null;
    var glassReturning = false;
    var glassRetriedSession = null;
    function stopGlassEditorWatch() {
        if (glassEditorWatch) { window.clearInterval(glassEditorWatch); glassEditorWatch = null; }
    }
    // Once Glass's has the window it is cross-origin, and the one thing this
    // page may still read of it is how deep its frame tree goes. The provider's
    // start-up stall (issue 1065) leaves its frameset skeleton with no working
    // frame loaded: the window, its child frame and that frame's empty frames,
    // three levels; a working editor nests its panes four deep and more.
    // ponytail: assumes the 2026 acofr.php/acofr2.php framesets. A flatter
    // provider page makes this silent; it never reads a loaded editor as stalled.
    function frameDepth(frame, cap) {
        try {
            var deepest = 0;
            for (var i = 0; i < frame.length && deepest < cap - 1; i++) {
                deepest = Math.max(deepest, frameDepth(frame[i], cap - 1));
            }
            return 1 + deepest;
        } catch (_) { return 1; }
    }
    // After the handoff: a window closed without a return is said; an estimator
    // whose frames have not grown within the wait is pressed again once, the
    // same press as the staff member's (operator, 10 October 2026), then said.
    function watchGlassEditor() {
        stopGlassEditorWatch();
        var host = record.querySelector('[data-glass-controls="launch"]');
        var popup = glassWindow;
        if (!host || !popup || typeof popup.length !== 'number') { return; }
        var wait = Number(host.dataset.glassEditorWait) || 30000;
        var since = Date.now();
        var loaded = false;
        glassEditorWatch = window.setInterval(function () {
            if (glassReturning || glassOpening) { stopGlassEditorWatch(); return; }
            if (popup.closed) {
                stopGlassEditorWatch();
                refreshGlassControls().then(function (state) {
                    if (state === 'Active') { showActionError(host.dataset.glassClosedNotice); }
                }).catch(function (error) { showActionError(error.message); });
                return;
            }
            if (loaded) { return; }
            if (frameDepth(popup, 4) >= 4) { loaded = true; return; }
            if (Date.now() - since < wait) { return; }
            stopGlassEditorWatch();
            var session = record.querySelector('[data-glass-controls="session"]');
            var sessionId = session && session.dataset.glassId;
            var launch = record.querySelector('form[data-glass-slot="launch"]');
            if (launch && sessionId && glassRetriedSession !== sessionId) {
                glassRetriedSession = sessionId;
                launch.requestSubmit();
                return;
            }
            showActionError(host.dataset.glassStallNotice);
        }, 1000);
    }
    function finishGlassOpening() {
        glassOpening = false;
        if (glassWindowWatch) { window.clearInterval(glassWindowWatch); glassWindowWatch = null; }
        record.querySelectorAll('[data-glass-window]').forEach(function (form) {
            form.removeAttribute('aria-busy');
            idle(form);
            form.querySelectorAll('[data-busy-aside]').forEach(function (button) {
                button.removeAttribute('aria-disabled');
                button.removeAttribute('data-busy-aside');
            });
        });
    }
    function cancelGlassOpening() {
        if (glassWindow && !glassWindow.closed) { glassWindow.close(); }
        finishGlassOpening();
    }
    function refreshGlassControls() {
        var host = record.querySelector('[data-glass-controls="launch"]');
        if (!host) { return Promise.reject(new Error("Glass's controls are unavailable. Reload the Case.")); }
        var generation = ++glassRefreshGeneration;
        var lease = record.querySelector('#case-edit-form [name="editLeaseToken"]');
        return fetch(host.dataset.glassControlsUrl, {
            credentials: 'same-origin', cache: 'no-store',
            headers: { 'X-Pegasus-Edit-Lease': lease ? lease.value : '', 'Accept': 'text/html' }
        }).then(function (response) {
            if (!response.ok) { throw new Error("Glass's controls could not be refreshed. Reload the Case before retrying."); }
            return response.text();
        }).then(function (html) {
            if (generation !== glassRefreshGeneration) { return; }
            var parsed = new DOMParser().parseFromString(html, 'text/html');
            var nextLaunch = parsed.querySelector('[data-glass-controls="launch"]');
            var nextSession = parsed.querySelector('[data-glass-controls="session"]');
            var nextOutcome = parsed.querySelector('[data-glass-controls="outcome"]');
            if (!nextLaunch || !nextSession || !nextOutcome) { throw new Error("Sign in again to refresh Glass's controls."); }
            var current = record.querySelector('[data-glass-controls="session"]');
            if (current && current.dataset.glassId === nextSession.dataset.glassId
                && Number(current.dataset.glassVersion) > Number(nextSession.dataset.glassVersion)) { return; }
            var saved = anchor();
            var focused = document.activeElement;
            var focusedHost = focused && focused.closest('[data-glass-controls]');
            var focusSelector = focusedHost && (focused.name ? '[name="' + focused.name + '"]' : focused.tagName.toLowerCase());
            [nextLaunch, nextOutcome, nextSession].forEach(function (next) {
                var old = record.querySelector('[data-glass-controls="' + next.dataset.glassControls + '"]');
                if (!old) { return; }
                // The Close dialog lives in the session host: it closes
                // before the host goes, so nothing stays inert behind it.
                old.querySelectorAll('[data-dialog]:not([hidden])').forEach(function (dialog) {
                    if (typeof dialog.pegasusClose === 'function') { dialog.pegasusClose(); }
                });
                old.replaceWith(next);
                bindMounted(next);
            });
            if (focusSelector) {
                var replacement = record.querySelector('[data-glass-controls="' + focusedHost.dataset.glassControls + '"] ' + focusSelector);
                if (replacement) { replacement.focus({ preventScroll: true }); }
            }
            keep(saved);
            return nextSession.dataset.glassState;
        });
    }
    window.pegasusGlassHandoff = function () {
        return refreshGlassControls().catch(function (error) { showActionError(error.message); }).finally(function () {
            finishGlassOpening();
            watchGlassEditor();
        });
    };
    // Updates the Case workspace in place after the viewer files a video
    // snapshot, keeping [data-case-viewer-host] untouched so playback stays at
    // its current timestamp.
    window.pegasusCaseWorkspaceApplySnapshot = function (html) {
        var parsed = new DOMParser().parseFromString(html, 'text/html');
        var incoming = parsed.querySelector('[data-case-record]');
        if (!incoming) { throw new Error('The server did not return the Case.'); }
        var alert = parsed.querySelector('[data-case-notices] [role="alert"]');
        ['[data-case-notices]', '[data-case-ribbon-facts]', '[data-case-ribbon-actions]', '[data-case-aside]'].forEach(function (selector) {
            var current = document.querySelector(selector);
            var next = parsed.querySelector(selector);
            if (current && next) { current.replaceWith(next); bindMounted(next); }
        });
        var currentFiles = sectionFor('files');
        var nextFiles = parsed.getElementById('section-files');
        if (currentFiles && nextFiles && !nextFiles.hasAttribute('data-lazy')) {
            var activeTab = currentFiles.getAttribute('data-file-tabs-active');
            if (window.pegasusCasePreparation && window.pegasusCasePreparation.adopt) {
                Array.prototype.forEach.call(nextFiles.querySelectorAll('[data-preparation-card]'), function (tile) {
                    window.pegasusCasePreparation.adopt(tile.getAttribute('data-preparation-occurrence'), tile);
                });
            }
            var part = sectionPart(currentFiles);
            var incomingPart = sectionPart(nextFiles);
            part.slice(1).forEach(function (dialog) { dialog.remove(); });
            currentFiles.replaceWith.apply(currentFiles, incomingPart);
            bindMounted(main);
            if (activeTab) { openSubTab(nextFiles, activeTab); }
        }
        var previousVersion = record.getAttribute('data-case-version');
        var nextVersion = incoming.getAttribute('data-case-version');
        var nextLease = incoming.querySelector('[name="editLeaseToken"]');
        if (nextVersion !== null && nextVersion !== previousVersion) {
            Array.prototype.forEach.call(document.querySelectorAll('form'), function (form) {
                var version = form.querySelector('[name="expectedVersion"], [name="expectedCaseVersion"]');
                if (version && version.value === previousVersion) { version.value = nextVersion; }
                var lease = form.querySelector('[name="editLeaseToken"]');
                if (lease && nextLease && incoming.getAttribute('data-case-editing') === 'true') {
                    lease.value = nextLease.value;
                }
            });
            record.setAttribute('data-case-version', nextVersion);
        }
        if (incoming.getAttribute('data-case-editing') === 'true') { redrawWanted = true; }
        measure();
        announceNotices();
        return !alert;
    };
    window.pegasusGlassReturn = function (url) {
        if (!samePage(url) || new URL(url, window.location.href).origin !== window.location.origin) {
            return Promise.reject(new Error('The Glass return does not belong to this Case.'));
        }
        glassReturning = true;
        stopGlassEditorWatch();
        // The controls first; then, once any change not yet sent has landed,
        // the Case as it now stands, the recorded spec included.
        return refreshGlassControls().then(function () {
            return new Promise(function (resolve, reject) {
                afterCommit(function () {
                    var versionBeforeRead = record.getAttribute('data-case-version');
                    var generationBeforeRead = glassRefreshGeneration;
                    fetch(url, { credentials: 'same-origin', cache: 'no-store' }).then(function (response) {
                        if (!response.ok || !samePage(response.url)) { throw new Error('The Case could not be refreshed.'); }
                        return response.text();
                    }).then(function (html) {
                        // A post or another refresh may have finished during this
                        // read. An older response cannot put the record back on
                        // its old version.
                        if (submitting || generationBeforeRead !== glassRefreshGeneration
                            || versionBeforeRead !== record.getAttribute('data-case-version')) { return; }
                        if (!swap(html)) { throw new Error('The Case could not be refreshed.'); }
                    }).then(resolve, reject);
                    // A change the Case refused stays on the page for another
                    // go, so the Case is not read over it.
                }, resolve);
            });
        }).catch(function (error) { showActionError(error.message); throw error; }).finally(finishGlassOpening);
    };
    document.addEventListener('submit', function (event) {
        var form = event.target;
        if (!(form instanceof HTMLFormElement) || !form.hasAttribute('data-glass-window')) { return; }
        event.preventDefault();
        if (glassOpening) { return; }
        // An answer to the import question closes its dialog before
        // the window opens, so focus returning to the page does not pull it
        // back over Glass's; the form is found again by its action below.
        var asking = form.closest('[data-dialog]');
        if (asking && !asking.hidden && typeof asking.pegasusClose === 'function') { asking.pegasusClose(); }
        var windowName = 'pegasus-glass-' + window.location.pathname;
        // The window opens on Pegasus's own waiting card, so it is never blank
        // while the launch is on its way (v52 G); the launch then posts into it.
        glassWindow = window.open(
            form.getAttribute('data-glass-starting') || '', windowName, 'popup=yes,width=1280,height=900');
        if (!glassWindow) { showActionError("Allow pop-ups for Pegasus, then open Glass's again."); return; }
        glassOpening = true;
        glassReturning = false;
        stopGlassEditorWatch();
        form.setAttribute('aria-busy', 'true');
        busy(form, event.submitter || null);
        glassWindowWatch = window.setInterval(function () {
            if (glassWindow.closed) { finishGlassOpening(); }
        }, 500);
        var action = form.getAttribute('action');
        // A change not yet sent lands first, and the launch carries the
        // Case's current lease and session version, never a detached form's.
        afterCommit(function () {
            var next = Array.from(record.querySelectorAll('form[data-glass-window]')).find(function (candidate) {
                return candidate.getAttribute('action') === action;
            });
            if (!next || glassWindow.closed) {
                cancelGlassOpening();
                showActionError("Glass's was not opened. Check the Case and try again.");
                return;
            }
            next.target = windowName;
            next.setAttribute('aria-busy', 'true');
            // Opening ends as the launch reaches the pop-up; the controls
            // stand aside while Glass's is open there.
            idle(form);
            idle(next);
            next.querySelectorAll('button[type="submit"]').forEach(function (button) {
                button.setAttribute('aria-disabled', 'true');
                button.setAttribute('data-busy-aside', '');
            });
            HTMLFormElement.prototype.submit.call(next);
        }, cancelGlassOpening);
    });

    // ---- the section-head Edit posts the ribbon's claim and remembers the
    //      section so the swapped page keeps the reader where they were ------
    document.addEventListener('click', function (event) {
        var edit = event.target.closest('[data-section-edit]');
        if (!edit || !record.contains(edit)) {
            return;
        }
        var key = edit.getAttribute('data-section-edit');
        var form = edit.closest('form');
        var field = form && form.querySelector('input[name="section"]');
        if (field) {
            field.value = key;
        }
    });

    // ---- init ------------------------------------------------------------------
    measure();
    bindEstimateImport(record);
    mountApproaching();
    spy();
    bindHeartbeat();
    bindEditWatch();
    bindEditControls();
    var addressed = new URLSearchParams(window.location.search).get('section');
    if (addressed && addressed.trim().toLowerCase() !== 'overview') {
        jumpTo(addressed.trim().toLowerCase(), false);
    }
})();


// --- retained helpers: the Send report's Files rows, the Glass's window and its return ---
(function () {
    'use strict';
    // The composer's Files rows (v48 items D and E): Rename shows the stem
    // beside a fixed .pdf, or a Case file's own extension (data-extension);
    // Enter or leaving keeps the name, Escape puts it back, Reset restores the
    // policy or filed name. A changed name posts as the row's hidden name
    // field; the policy name posts nothing.
    function bindReportFiles(root) {
        root.querySelectorAll('[data-report-files] [data-send-file]').forEach(function (row) {
            var rename = row.querySelector('[data-rename-file]');
            var editor = row.querySelector('[data-send-file-rename]');
            var stem = row.querySelector('[data-send-file-stem]');
            var reset = row.querySelector('[data-send-file-reset]');
            var posted = row.querySelector('[data-send-file-name]');
            var label = row.querySelector('[data-send-file-label]');
            var open = row.querySelector('.send-file-open');
            if (!rename || !editor || !stem || !posted || !label || row.dataset.fileBound) { return; }
            row.dataset.fileBound = 'true';
            var defaultName = row.getAttribute('data-default-name') || '';
            var extension = row.hasAttribute('data-extension') ? row.getAttribute('data-extension') : '.pdf';
            function stemOf(name) {
                return extension && name.toLowerCase().endsWith(extension.toLowerCase()) ? name.slice(0, -extension.length) : name;
            }
            function current() { return posted.value || defaultName; }
            // Rename's accessible name follows the shown name, as v48 drew it.
            var renameWord = rename.getAttribute('title') || '';
            function show(name) {
                label.textContent = name;
                rename.setAttribute('aria-label', renameWord + ' ' + name);
                if (open) { open.setAttribute('data-file-name', name); }
            }
            function start() {
                stem.value = stemOf(current());
                editor.hidden = false;
                open && (open.hidden = true);
                stem.focus();
                stem.select();
            }
            // Enter, Escape, Rename and Reset return focus to Rename; leaving
            // the box for another field keeps the name and leaves focus where
            // staff put it.
            function end(keep, refocus) {
                if (keep) {
                    var typed = stem.value.trim();
                    var name = typed.length ? typed + extension : defaultName;
                    posted.value = name === defaultName ? '' : name;
                    show(name);
                }
                editor.hidden = true;
                open && (open.hidden = false);
                if (refocus) { rename.focus(); }
            }
            rename.addEventListener('click', function () { editor.hidden ? start() : end(true, true); });
            // The box owns its Escape (data-own-escape): the dialog stays open.
            stem.addEventListener('keydown', function (event) {
                if (event.key === 'Enter') { event.preventDefault(); end(true, true); }
                if (event.key === 'Escape') { event.preventDefault(); end(false, true); }
            });
            stem.addEventListener('blur', function () {
                // Reset is a click on the same row: let it act before the row closes.
                window.setTimeout(function () { if (!editor.hidden && !editor.contains(document.activeElement)) { end(true, false); } }, 0);
            });
            if (reset) {
                reset.addEventListener('click', function () {
                    stem.value = stemOf(defaultName);
                    end(true, true);
                });
            }
        });
    }

    bindReportFiles(document);
    (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bindReportFiles);
})();


// --- vehicle -----------------------------------------------------------------
// --- Inspection details and Vehicle (lane A) -------------------------------
// The Inspect-at choice filling the address input is site.js's Inspect-at
// block, bound per root through window.pegasusMountBinders, so an in-place
// swap re-binds it. The
// lookup and the Save are plain forms the frame posts in place. The Vehicle
// and Inspection sections read and edit with the shared one-geometry cells.
//
// The mileage source follows the figure (operator, 12 October 2026): a figure
// staff typed is Custom. It reads Custom as soon as the box differs from the
// figure the section opened with, or once a typed figure has been sent; the
// server renders the same after the save.
(function () {
    'use strict';

    function bind(root) {
        root.querySelectorAll('[data-mileage-source]').forEach(function (cell) {
            var section = cell.closest('[data-section="vehicle"]');
            var box = section ? section.querySelector('#edit-mileage') : null;
            if (!box || box.dataset.mileageSourceBound === 'true') {
                return;
            }
            box.dataset.mileageSourceBound = 'true';
            var read = cell.querySelector('.fv');
            box.addEventListener('input', function () {
                var opened = cell.getAttribute('data-mileage-opened') || '';
                var unchanged = box.value === opened && box.defaultValue === opened;
                var word = box.value === '' ? ''
                    : unchanged ? cell.getAttribute('data-source-word') || ''
                    : cell.getAttribute('data-custom-word');
                read.textContent = word || cell.getAttribute('data-absent-word');
                read.classList.toggle('empty', !word);
            });
        });
    }
    bind(document);
    (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bind);
})();


// --- damage: impacts entered by hand, markers for the picture (v46) ----------
// The bursts on the plan are one view of the markers JSON the Save reads from
// the section's hidden input: pressing and dragging on the vehicle sizes a
// disc (no smaller or wider than Core allows), dragging a disc moves it, and
// Clear markers removes them all. A marker is a position only; dragging never
// removes one. Beside the plan, the impact rows are one view of the impacts
// JSON: Add impact adds a blank row, a row's × (Clear) removes it, and every
// change writes the rows back and recomposes the Incident narrative from
// Core's sentence and words, one line to a sentence. Skip impacts (v47) stands
// beside Add impact while no row exists: ticking it greys out Add impact, a
// row hides it and clearing the last row offers it again, unticked. The page
// renders all of it server-side; this
// keeps it in step while the section edits. Outside a session nothing is live
// (D21: absent, not disabled).
(function () {
    'use strict';

    var SVG_NS = 'http://www.w3.org/2000/svg';

    function bind(root) {
        Array.prototype.slice.call(root.querySelectorAll('[data-damage-editor]')).forEach(function (editor) {
            if (editor.dataset.damageBound === 'true') {
                return;
            }
            editor.dataset.damageBound = 'true';

            var editable = editor.getAttribute('data-damage-editable') === 'true';
            bindMarkers(editor, editable);
            bindImpacts(editor);
        });
    }

    function bindMarkers(editor, editable) {
        var input = editor.querySelector('[data-damage-input]');
        var svg = editor.querySelector('svg.damage-diagram');
        var layer = editor.querySelector('[data-damage-marks]');
        var clear = editor.querySelector('[data-damage-clear-markers]');
        var plan;
        try { plan = JSON.parse(editor.getAttribute('data-damage-plan') || '{}'); } catch (_) { plan = {}; }
        var box = plan.box || { x: 0, y: 0, w: 1, h: 1 };
        // Core's disc limits, served in the plan table: no second copy here.
        var minRadius = plan.minRadius * box.w;
        var maxRadius = plan.maxRadius * box.w;
        var marginX = plan.margin ? plan.margin.x * box.w : 0;
        var marginY = plan.margin ? plan.margin.y * box.h : 0;
        // Core's one comic burst (DamageBurst), drawn over each disc.
        var burst = plan.burst;

        // The disc the page drew for each marker is read back, so the opening
        // view is the recorded one. `unit` is the disc in the plan's own
        // terms, as it is saved.
        var marks = Array.prototype.slice.call(layer ? layer.querySelectorAll('[data-mark] circle.area') : []).map(function (shown) {
            var disc = { x: +shown.getAttribute('cx'), y: +shown.getAttribute('cy'), r: +shown.getAttribute('r') };
            return { disc: disc, unit: toUnit(disc) };
        });
        try {
            var stored = JSON.parse(input ? input.value : (editor.getAttribute('data-damage-markers') || '[]'));
            if (Array.isArray(stored) && stored.length === marks.length) {
                marks.forEach(function (mark, index) {
                    mark.unit = { x: +stored[index].x, y: +stored[index].y, r: +stored[index].r };
                });
            }
        } catch (_) { /* the drawn discs stand */ }

        function format(value) {
            return String(Math.round(value * 10) / 10);
        }
        function persist() {
            if (input) {
                input.value = JSON.stringify(marks.map(function (mark) { return mark.unit; }));
                input.dispatchEvent(new Event('input', { bubbles: true }));
            }
        }
        // A disc in the plan's own terms, as Core stores it: the centre as
        // fractions of the body box, the radius as a fraction of its width.
        function round4(value) {
            return Math.round(value * 10000) / 10000;
        }
        function toUnit(disc) {
            return { x: round4((disc.x - box.x) / box.w), y: round4((disc.y - box.y) / box.h), r: round4(disc.r / box.w) };
        }
        function fromUnit(unit) {
            return { x: box.x + unit.x * box.w, y: box.y + unit.y * box.h, r: unit.r * box.w };
        }
        // A disc's centre stays on the body box or within Core's margin around
        // it, and its radius between the smallest and the largest disc Core accepts.
        function bound(disc) {
            disc.x = Math.max(box.x - marginX, Math.min(box.x + box.w + marginX, disc.x));
            disc.y = Math.max(box.y - marginY, Math.min(box.y + box.h + marginY, disc.y));
            disc.r = Math.max(minRadius, Math.min(maxRadius, disc.r));
            return disc;
        }
        function svgPoint(event) {
            var point = svg.createSVGPoint();
            point.x = event.clientX;
            point.y = event.clientY;
            var mapped = point.matrixTransform(svg.getScreenCTM().inverse());
            return { x: mapped.x, y: mapped.y };
        }
        // On the drawing's outline: its body, tyres and mirrors (and a
        // motorbike's frame and bars), as Core lists them, or within Core's
        // leeway of it: the outline's stroke, as wide as twice the leeway.
        function onVehicle(x, y) {
            var point = svg.createSVGPoint();
            point.x = x;
            point.y = y;
            return Array.prototype.slice.call(svg.querySelectorAll('.dv-hit path')).some(function (path) {
                return path.isPointInFill(point) || path.isPointInStroke(point);
            });
        }
        // The burst over a disc, as Core draws it (DamagePlanGeometry.BurstPath).
        function burstPath(disc) {
            var vertices = [];
            for (var i = 0; i < burst.points * 2; i++) {
                var theta = (burst.rotation - 90) * Math.PI / 180 + i * Math.PI / burst.points;
                var reach = i % 2 ? disc.r * (1 - burst.depth) : disc.r;
                var wave = 1 + burst.jitter * (Math.sin(theta * 3.7 + burst.points * 0.31) + Math.cos(theta * 2.1 + burst.rotation * 0.07)) * 0.35;
                vertices.push(format(disc.x + Math.cos(theta) * reach * wave * burst.stretchX) + ' ' + format(disc.y + Math.sin(theta) * reach * wave * burst.stretchY));
            }
            return 'M' + vertices.join(' L') + ' Z';
        }
        function render() {
            if (!layer) {
                return;
            }
            while (layer.firstChild) { layer.removeChild(layer.firstChild); }
            marks.forEach(function (mark, index) {
                var group = document.createElementNS(SVG_NS, 'g');
                group.setAttribute('class', 'dm');
                group.setAttribute('data-mark', String(index));
                var area = document.createElementNS(SVG_NS, 'circle');
                area.setAttribute('class', 'area');
                area.setAttribute('cx', format(mark.disc.x));
                area.setAttribute('cy', format(mark.disc.y));
                area.setAttribute('r', format(mark.disc.r));
                group.appendChild(area);
                var shape = document.createElementNS(SVG_NS, 'path');
                shape.setAttribute('class', 'burst');
                shape.setAttribute('d', burstPath(mark.disc));
                shape.setAttribute('fill', burst.fill);
                shape.setAttribute('fill-opacity', String(burst.opacity));
                shape.setAttribute('stroke', burst.line);
                shape.setAttribute('stroke-width', String(burst.lineWidth));
                shape.setAttribute('stroke-linejoin', 'round');
                group.appendChild(shape);
                layer.appendChild(group);
            });
        }

        if (!editable || !svg || !layer || !burst) {
            return;
        }
        // The plan: pressing on the vehicle and dragging sizes a new disc;
        // dragging a disc moves it. The disc is kept as drawn.
        var drawing = null;
        svg.addEventListener('pointerdown', function (event) {
            var point = svgPoint(event);
            var hit = event.target.closest ? event.target.closest('[data-mark]') : null;
            if (hit) {
                var moved = marks[+hit.getAttribute('data-mark')];
                if (!moved) {
                    return;
                }
                drawing = { mark: moved, move: true, changed: false, dx: moved.disc.x - point.x, dy: moved.disc.y - point.y };
            } else {
                if (!onVehicle(point.x, point.y)) {
                    return;
                }
                var mark = { disc: bound({ x: point.x, y: point.y, r: 12 }), unit: null };
                marks.push(mark);
                drawing = { mark: mark, move: false, changed: true };
            }
            event.preventDefault();
            svg.setPointerCapture(event.pointerId);
            render();
        });
        svg.addEventListener('pointermove', function (event) {
            if (!drawing) {
                return;
            }
            var point = svgPoint(event);
            drawing.changed = true;
            if (drawing.move) {
                drawing.mark.disc.x = point.x + drawing.dx;
                drawing.mark.disc.y = point.y + drawing.dy;
            } else {
                drawing.mark.disc.r = Math.hypot(point.x - drawing.mark.disc.x, point.y - drawing.mark.disc.y);
            }
            bound(drawing.mark.disc);
            render();
        });
        var finish = function () {
            if (!drawing) {
                return;
            }
            // A press on a disc that did not move it changes nothing.
            if (!drawing.changed) {
                drawing = null;
                return;
            }
            // Kept as drawn, at the precision it is saved at.
            drawing.mark.unit = toUnit(drawing.mark.disc);
            drawing.mark.disc = fromUnit(drawing.mark.unit);
            drawing = null;
            render();
            persist();
        };
        svg.addEventListener('pointerup', finish);
        svg.addEventListener('pointercancel', finish);
        if (clear) {
            clear.addEventListener('click', function () {
                marks = [];
                render();
                persist();
            });
        }
    }

    // The impact rows: Add impact, the row's ×, and the values written back
    // as the one JSON value the Save reads. The Incident narrative follows
    // the rows that name both a severity and a location, unless the Engineer
    // has written their own Nature of Incident wording.
    function bindImpacts(editor) {
        var root = editor.querySelector('[data-impacts]');
        var input = root ? root.querySelector('[data-impacts-input]') : null;
        if (!root || !input) {
            return;
        }
        var rows = root.querySelector('[data-impacts-rows]');
        var head = root.querySelector('[data-impacts-head]');
        var empty = root.querySelector('[data-impacts-empty]');
        var template = root.querySelector('[data-impacts-template]');
        var add = root.querySelector('[data-impacts-add]');
        var skip = root.querySelector('[data-impacts-skip]');
        var skipInput = skip ? skip.querySelector('input[type="checkbox"]') : null;
        var narrative = editor.querySelector('[data-damage-narrative]');
        var follows = editor.getAttribute('data-damage-narrative-follows') === 'true';
        var absent = editor.getAttribute('data-damage-absent') || '';
        var words;
        try { words = JSON.parse(editor.getAttribute('data-damage-narrative-table') || '{}'); } catch (_) { words = {}; }

        function all() {
            return Array.prototype.slice.call(rows.querySelectorAll('[data-impact-row]'));
        }
        function valueOf(row, selector) {
            var control = row.querySelector(selector);
            return control ? control.value.trim() : '';
        }
        function impacts() {
            return all().map(function (row) {
                return {
                    severity: valueOf(row, '[data-impact-severity]'),
                    location: valueOf(row, '[data-impact-location]'),
                    note: valueOf(row, '[data-impact-note]')
                };
            });
        }
        function recompose(list) {
            if (!narrative || !follows || !words.sentence) {
                return;
            }
            var text = list.filter(function (impact) {
                return impact.severity && impact.location && words.severities[impact.severity] && words.locations[impact.location];
            }).map(function (impact) {
                return words.sentence
                    .split('{severity}').join(words.severities[impact.severity])
                    .split('{location}').join(words.locations[impact.location]);
            }).join('\n');
            narrative.textContent = text ? '' : absent;
            if (text) {
                text.split('\n').forEach(function (sentence) {
                    var line = document.createElement('span');
                    line.className = 'fv-line';
                    line.textContent = sentence;
                    narrative.appendChild(line);
                });
            }
            narrative.classList.toggle('empty', !text);
            narrative.classList.toggle('multi', text.indexOf('\n') >= 0);
        }
        function sync() {
            var list = impacts();
            input.value = JSON.stringify(list.filter(function (impact) {
                return impact.severity || impact.location || impact.note;
            }));
            input.dispatchEvent(new Event('input', { bubbles: true }));
            var count = list.length;
            if (head) { head.hidden = count === 0; }
            if (empty) { empty.hidden = count > 0; }
            offerSkip(count === 0);
            recompose(list);
        }
        // Skip impacts is offered only while no row exists, and is never left
        // ticked beside one.
        function offerSkip(offered) {
            if (!skip) {
                return;
            }
            skip.hidden = !offered;
            if (!offered && skipInput) { skipInput.checked = false; }
            if (add) { add.disabled = !!(skipInput && skipInput.checked); }
        }
        if (skipInput && add) {
            skipInput.addEventListener('change', function () {
                add.disabled = skipInput.checked;
            });
        }
        if (add && template) {
            add.addEventListener('click', function () {
                var row = template.content.firstElementChild.cloneNode(true);
                rows.appendChild(row);
                if (head) { head.hidden = false; }
                if (empty) { empty.hidden = true; }
                offerSkip(false);
                var first = row.querySelector('select');
                if (first) { first.focus(); }
            });
        }
        rows.addEventListener('click', function (event) {
            var clear = event.target.closest('[data-impact-clear]');
            if (!clear) {
                return;
            }
            var row = clear.closest('[data-impact-row]');
            var next = row.nextElementSibling || row.previousElementSibling;
            row.remove();
            sync();
            var focus = next ? next.querySelector('select') : add;
            if (focus) { focus.focus(); }
        });
        function changed(event) {
            var control = event.target.closest('[data-impact-severity], [data-impact-location], [data-impact-note]');
            if (!control) {
                return;
            }
            // The value reads where the control edits.
            var value = control.parentElement.querySelector('.fv');
            if (value) {
                value.textContent = control.tagName === 'SELECT'
                    ? (control.value ? control.options[control.selectedIndex].text : '')
                    : control.value.trim();
                value.classList.toggle('empty', !value.textContent);
            }
            sync();
        }
        rows.addEventListener('change', changed);
        rows.addEventListener('input', changed);
    }

    bind(document);
    (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bind);
})();


// --- valuation -----------------------------------------------------------------
// --- Valuation: the guide cards, the calculator's preview and additions --------
// The figures are Core's arithmetic: every change posts the selection to the
// PreviewValuation handler. The proposal it answers fills the Engineer's Value
// box, which is the one place the figure stands, and the commercial VAT and
// previous total loss amounts go beside their own controls (operator,
// 6 October 2026). The calculator's controls and the Basis radios belong to
// the Case form, so the Case's save records a changed calculation (one Save,
// 23 September 2026).
//
// A click anywhere on a guide card is the Engineer's decision to use it
// (operator, 8 October 2026): its name, labels, figures, boxes and padding,
// all but its own buttons and links. It chooses the card as the basis and
// switches on the selection.Use field, so the Case Save records the
// calculation against it and writes the report's Retail and Trade from it,
// even when it is the card the page opened on. A card typed in the same edit
// has no identity yet, so it is named to the Save by its source. A card with
// no retail answers the click with its own sentence; a click into one of its
// boxes is the Engineer about to type one.
//
// Get valuation that answers with a retail chooses its card the same way.
// The last decision wins: the section
// remembers the card the Engineer last decided on, the last Get valuation
// pressed or the last card clicked, and an answer chooses its card only while
// that card is still the decision; any other answer fills its card and leaves
// the choice alone. A section with a lookup in flight is not redrawn by a
// catch up (holdsUnsent), so the answer lands on the card that was pressed.
//
// The preview shows what the Save will use (operator, 28 September 2026): it
// posts the chosen card's retail as typed and the claimant's VAT position as
// the form holds it, so an unsaved figure is calculated, not the recorded one.
// While a preview is pending the amounts are dimmed, and a failed one says so;
// a calculation Core cannot work out shows its own reason.
//
// The section head's figure and the recorded source's word on the Engineer's
// Value label are the Case as saved: each commit carries them forward and
// they are redrawn then, with no reload. The word shows only while the box
// holds the recorded calculation's figure.
(function () {
    'use strict';

    var VAT_FIELD = 'assessmentFields[settlement.claimant_vat_registered]';

    // What the Engineer set on the calculator that the Save records nowhere:
    // an Other row ticked and still short of its name or its amount,
    // and every control while no card is chosen. A section drawn
    // afresh from the Case comes back without them, so they are kept here
    // and put back as the section binds. Leaving the edit lets them go.
    var kept = null;
    document.addEventListener('pegasus:case-swapped', function () {
        if (!document.querySelector('[data-valuation-form]')) { kept = null; }
    });

    // What a guide card or the calculation is telling the Engineer: a card's
    // notice (its source cannot value the vehicle, or refused), its "enter the
    // retail" sentence, and a calculation that failed or that Core refused.
    // Each is shown again in a section drawn afresh, until the card is acted on
    // again or the Case supersedes it: the card drawn afresh holds other
    // figures (a retail, for the sentence), or a calculation is worked out or
    // recorded. Leaving the edit lets go of them.
    var said = null;
    document.addEventListener('pegasus:case-swapped', function () {
        if (!document.querySelector('[data-valuation-form]')) { said = null; }
    });
    function figure(card, box, recorded) {
        var input = card.querySelector(box);
        return input ? input.value : (card.getAttribute(recorded) || '');
    }
    function figures(card) {
        return figure(card, '[data-valuation-retail]', 'data-retail') + '|' + figure(card, '[data-valuation-trade]', 'data-trade');
    }
    function cardSaid(card) {
        var source = card ? card.getAttribute('data-valuation-source-card') : null;
        if (!source) { return null; }
        said = said || { cards: {}, preview: null };
        return said.cards[source] || (said.cards[source] = { notice: null, needs: false });
    }
    // The card's "enter the retail" sentence, shown or put away.
    function needsRetail(card, on) {
        var needs = card.querySelector('[data-valuation-needs-retail]');
        if (needs) {
            needs.hidden = !on;
            if (on) { needs.setAttribute('role', 'status'); }
        }
        var entry = cardSaid(card);
        if (entry) { entry.needs = on; }
    }
    // A card drawn afresh shows again what it was showing, unless the Case
    // has moved it on since.
    function sayAgain(card) {
        var entry = said && said.cards[card.getAttribute('data-valuation-source-card')];
        if (!entry) { return; }
        if (entry.notice && entry.notice.figures === figures(card)) {
            showNotice(card.querySelector('[data-valuation-notice]'), true, entry.notice.message, entry.notice.tone);
        } else {
            entry.notice = null;
        }
        if (entry.needs && !(parseFloat(figure(card, '[data-valuation-retail]', 'data-retail')) > 0)) {
            needsRetail(card, true);
        } else {
            entry.needs = false;
        }
    }

    // The Case form's own fields that a request carries, chosen by name.
    function caseFields(keep) {
        var body = new FormData();
        var caseForm = document.getElementById('case-edit-form');
        if (caseForm) {
            new FormData(caseForm).forEach(function (value, name) {
                if (keep(name)) { body.append(name, value); }
            });
        }
        return body;
    }
    function isSelection(name) { return typeof name === 'string' && name.indexOf('selection.') === 0; }

    function bind(root) {
        root.querySelectorAll('[data-valuation-form]').forEach(function (calc) {
            if (calc.dataset.valuationBound === 'true') {
                return;
            }
            calc.dataset.valuationBound = 'true';
            var section = calc.closest('.record-section') || document;
            var host = section.querySelector('[data-valuation-preview-host]');
            var basisName = section.querySelector('[data-valuation-basis-name]');
            var savedInput = section.querySelector('[data-valuation-recorded-state]');
            var sourceInput = section.querySelector('[data-valuation-source-input]');
            var useInput = section.querySelector('[data-valuation-use-input]');
            var ptlToggle = section.querySelector('[data-valuation-ptl-toggle]');
            var previewUrl = calc.getAttribute('data-preview-url');
            var timer = null;
            var inFlight = null;

            // A calculator control: one of this section's selection fields of
            // the Case form (the guide cards' own boxes are the Case's too, but
            // they are the cards, not the calculation).
            function belongs(control) {
                return !!control && isSelection(control.name);
            }

            // The card the calculation starts from: the checked Basis radio, or
            // the card named by source when it was typed in this edit.
            function chosenCard() {
                var checked = section.querySelector('[data-valuation-basis]:checked');
                if (checked) {
                    return checked.closest('[data-valuation-card]');
                }
                if (sourceInput && !sourceInput.disabled && sourceInput.value) {
                    return section.querySelector('[data-valuation-source-card="' + sourceInput.value + '"]');
                }
                return null;
            }

            function busy(on) {
                if (on) { calc.setAttribute('aria-busy', 'true'); } else { calc.removeAttribute('aria-busy'); }
            }

            // What each adjustment comes to, beside its own control: Core's
            // amounts from the preview, or nothing where there are none.
            function paintAmounts(proposal) {
                ['vat', 'ptl'].forEach(function (name) {
                    var cell = section.querySelector('[data-valuation-amount="' + name + '"]');
                    if (cell) {
                        cell.textContent = proposal ? (proposal.getAttribute('data-valuation-' + name + '-amount') || '') : '';
                    }
                });
            }

            // The calculation could not be refreshed: say so, rather than
            // leaving the last amounts standing as if they were current.
            function showFailure() {
                if (!host) { return; }
                var notice = document.createElement('div');
                notice.className = 'notice notice--danger';
                notice.setAttribute('role', 'alert');
                notice.setAttribute('data-valuation-error', '');
                notice.textContent = calc.getAttribute('data-text-preview-failed')
                    || 'The calculation could not be updated.';
                host.textContent = '';
                host.appendChild(notice);
                paintAmounts(null);
                sayPreview();
            }
            // The calculation the Case records, which a save that records
            // one moves on.
            function recorded() {
                var opening = section.querySelector('input[name="selection.Opening"]');
                return opening ? opening.value : '';
            }
            // A failure or Core's refusal stands in the host until a
            // calculation is worked out or recorded; anything else there
            // lets it go.
            function sayPreview() {
                said = said || { cards: {}, preview: null };
                said.preview = host.querySelector('[data-valuation-error]') ? { html: host.innerHTML, recorded: recorded() } : null;
            }

            // The Case as saved: the section head's figure, and the recorded
            // source's word on the Engineer's Value label while the box holds
            // the recorded calculation's figure. A commit carries the saved
            // state forward, so both follow it with no reload; a figure typed
            // over the calculation takes the word away at once.
            function paintSaved(landed) {
                var state = null;
                try { state = savedInput ? JSON.parse(savedInput.value) : null; } catch (_) { /* An unreadable state redraws nothing. */ }
                if (!state) { return; }
                var head = section.querySelector('[data-valuation-head]');
                if (landed && head && state.head) { head.textContent = state.head; }
                var word = section.querySelector('[data-valuation-recorded-word]');
                var box = section.querySelector('[data-valuation-value="engineer"]');
                if (!word || !box) { return; }
                var holds = state.value !== null && state.word
                    && parseFloat(box.value) === parseFloat(state.value);
                word.hidden = !holds;
                if (holds) {
                    word.textContent = state.word;
                    word.classList.toggle('src-tag--ai', !!state.research);
                }
            }

            // The Engineer's Value box holds the last calculated figure until
            // the Engineer types over it. When a calculation cannot be worked
            // out or refreshed, that figure is out of date: the box goes back to
            // the recorded value and the decision to use the card is withdrawn,
            // so nothing stale is saved as if it were current.
            var lastProposal = null;
            function invalidate() {
                var box = section.querySelector('[data-valuation-value="engineer"]');
                if (box && lastProposal !== null && box.value === lastProposal) {
                    fill(section, '[data-valuation-value="engineer"]', box.defaultValue);
                }
                lastProposal = null;
                clearUse();
            }

            function preview() {
                if (!previewUrl || !host) {
                    return;
                }
                var body = caseFields(function (name) {
                    return name === '__RequestVerificationToken' || isSelection(name) || name === VAT_FIELD;
                });
                // The retail the Save will use: the chosen card's, as typed.
                var card = chosenCard();
                if (card) {
                    // Posted even when empty: an empty box is "no retail", which
                    // the Save reads the same way, never the recorded card.
                    body.append('basisRetail', shown(card, '[data-valuation-retail]', 'data-retail'));
                }
                if (inFlight) {
                    inFlight.abort();
                }
                inFlight = new AbortController();
                busy(true);
                fetch(previewUrl, {
                    method: 'POST',
                    body: body,
                    credentials: 'same-origin',
                    headers: { 'X-Requested-With': 'fetch', 'Accept': 'text/html' },
                    signal: inFlight.signal
                }).then(function (response) {
                    if (!response.ok) {
                        throw new Error('valuation preview: ' + response.status);
                    }
                    return response.text();
                }).then(function (html) {
                    busy(false);
                    host.innerHTML = html;
                    sayPreview();
                    var proposal = host.querySelector('[data-valuation-proposal]');
                    paintAmounts(proposal);
                    if (proposal) {
                        lastProposal = proposal.getAttribute('data-valuation-proposal');
                        fill(section, '[data-valuation-value="engineer"]', lastProposal);
                    } else {
                        invalidate();
                    }
                }).catch(function (error) {
                    if (error && error.name === 'AbortError') {
                        // A newer preview replaced this one and owns the state.
                        return;
                    }
                    busy(false);
                    showFailure();
                    invalidate();
                });
            }
            function schedule() {
                if (!previewUrl || !host) {
                    return;
                }
                // The amounts on screen are for figures that have since changed.
                busy(true);
                window.clearTimeout(timer);
                timer = window.setTimeout(preview, 250);
            }

            // The chosen card is drawn selected with its one word, and named
            // beside the Engineer's Value as the basis.
            function markChosen(card, name) {
                section.querySelectorAll('[data-valuation-card]').forEach(function (other) {
                    other.classList.toggle('sel', other === card);
                    var word = other.querySelector('[data-valuation-chosen-word]');
                    if (word) { word.hidden = other !== card; }
                });
                if (basisName) {
                    basisName.textContent = 'from ' + (name || 'guide') + ' retail';
                }
            }

            // The chosen card's figures as it shows them: an entry card's own
            // boxes, any other card as recorded.
            function shown(card, box, recorded) {
                var input = card.querySelector(box);
                return input ? input.value : (card.getAttribute(recorded) || '');
            }

            function clearUse() {
                if (useInput) { useInput.disabled = true; }
                if (sourceInput) { sourceInput.disabled = true; sourceInput.value = ''; }
                remember();
            }

            function paintAdditions() {
                section.querySelectorAll('[data-valuation-add], [data-valuation-vat-wrap]').forEach(function (row) {
                    var toggle = row.querySelector('input[type="checkbox"]');
                    row.classList.toggle('on', !!(toggle && toggle.checked));
                });
            }

            // An Other row is a value increase once it is ticked and has a
            // name and an amount above zero: the Save leaves it out
            // until then.
            function rowParts(row) {
                return {
                    toggle: row.querySelector('[data-preset-toggle]'),
                    name: row.querySelector('input[type="text"]'),
                    amount: row.querySelector('input[type="number"]')
                };
            }
            function otherState(row) {
                var parts = rowParts(row);
                var ticked = !!parts.toggle && parts.toggle.checked;
                var named = !!parts.name && parts.name.value.trim() !== '';
                var amount = parts.amount ? parts.amount.value : '';
                return {
                    counts: ticked && named && parseFloat(amount) > 0,
                    typing: ticked && !(named && parseFloat(amount) > 0),
                    blank: !ticked && !named && amount === ''
                };
            }
            function rows(selector) {
                return Array.prototype.slice.call(section.querySelectorAll(selector));
            }

            // Keeps what the Save records nowhere, as the screen now has it.
            function remember() {
                var deduction = section.querySelector('#f-valuation-deduction');
                var vat = section.querySelector('#f-valuation-vat');
                var ptl = section.querySelector('[data-valuation-ptl]:checked');
                var ptlCleared = !!section.querySelector('[data-valuation-ptl-preselected="true"]')
                    && !!ptlToggle && !ptlToggle.checked;
                var set = !!ptl || ptlCleared || (!!vat && vat.checked) || (!!deduction && deduction.value !== '')
                    || !!section.querySelector('[data-preset-toggle]:checked');
                var others = rows('[data-valuation-other]');
                kept = {
                    typing: others
                        .filter(function (row) { return otherState(row).typing; })
                        .map(function (row) {
                            var parts = rowParts(row);
                            return { name: parts.name.value, amount: parts.amount.value, at: others.indexOf(row) };
                        }),
                    unplaced: chosenCard() || !set ? null : {
                        rows: rows('[data-valuation-add]').map(function (row) {
                            var parts = rowParts(row);
                            return {
                                ticked: !!parts.toggle && parts.toggle.checked,
                                name: parts.name ? parts.name.value : null,
                                amount: parts.amount ? parts.amount.value : ''
                            };
                        }),
                        vat: !!vat && vat.checked,
                        ptl: ptl ? ptl.value : '',
                        deduction: deduction ? deduction.value : ''
                    }
                };
            }

            // A control put back holds what a commit already sent, so it is
            // its own default and the section stands as holding nothing unsent.
            function tick(box, on) {
                if (box) { box.checked = on; box.defaultChecked = on; }
            }
            function type(box, value) {
                if (box && value !== null) { box.value = value; box.defaultValue = value; }
            }

            // Puts back what was kept into a section drawn afresh. With no
            // card chosen when it was kept, every control returns as it was
            // set; if the Case has a card to start from now, the calculation
            // is worked out at once, unless Engineer's Value holds a figure
            // that would be replaced. Otherwise each Other row still being
            // typed returns to its own row when that is blank, else to the
            // first blank Other row: the recorded ones are drawn first.
            function putBack() {
                if (!kept) { return; }
                var unplaced = kept.unplaced;
                var all = rows('[data-valuation-add]');
                if (unplaced && unplaced.rows.length === all.length) {
                    all.forEach(function (row, index) {
                        var parts = rowParts(row);
                        tick(parts.toggle, unplaced.rows[index].ticked);
                        type(parts.name, unplaced.rows[index].name);
                        type(parts.amount, unplaced.rows[index].amount);
                    });
                    var vat = section.querySelector('#f-valuation-vat');
                    tick(vat && !vat.disabled ? vat : null, unplaced.vat);
                    rows('[data-valuation-ptl]').forEach(function (radio) { tick(radio, radio.value === unplaced.ptl); });
                    tick(ptlToggle, unplaced.ptl !== '');
                    type(section.querySelector('#f-valuation-deduction'), unplaced.deduction);
                    var value = section.querySelector('[data-valuation-value="engineer"]');
                    if (chosenCard() && value && value.value === '') { schedule(); }
                } else if (!unplaced) {
                    var others = rows('[data-valuation-other]');
                    var blanks = others.filter(function (row) { return otherState(row).blank; });
                    var own = kept.typing.map(function (was) {
                        var row = blanks.indexOf(others[was.at]) >= 0 ? others[was.at] : null;
                        if (row) { blanks.splice(blanks.indexOf(row), 1); }
                        return row;
                    });
                    kept.typing.forEach(function (was, index) {
                        var row = own[index] || blanks.shift();
                        if (!row) { return; }
                        var parts = rowParts(row);
                        tick(parts.toggle, true);
                        type(parts.name, was.name);
                        type(parts.amount, was.amount);
                    });
                }
            }

            // An Other row changes the calculation as it starts to count,
            // while it counts and as it stops. A row still being typed
            // changes nothing, so no figure is worked out for it.
            function stillTyping(control) {
                var row = control.closest('[data-valuation-other]');
                if (!row) { return false; }
                var counted = row.pegasusCounts === true;
                row.pegasusCounts = otherState(row).counts;
                return !counted && !row.pegasusCounts;
            }

            // Previous total loss: the tick box offers −10 % and −20 %, the
            // field's own radios. Ticking it starts at −20 %; unticking
            // clears the percentage, so none is posted.
            function paintPriorTotalLoss() {
                if (!ptlToggle) { return; }
                section.querySelectorAll('[data-valuation-ptl]').forEach(function (radio) {
                    radio.disabled = !ptlToggle.checked;
                });
            }
            if (ptlToggle) {
                ptlToggle.addEventListener('change', function () {
                    // The tick box is no field of the Case form: its radios
                    // carry the value, so it never stands as a change not
                    // yet sent, which would keep the section from redrawing.
                    ptlToggle.defaultChecked = ptlToggle.checked;
                    var radios = section.querySelectorAll('[data-valuation-ptl]');
                    var picked = section.querySelector('[data-valuation-ptl]:checked');
                    if (ptlToggle.checked && !picked && radios.length) {
                        picked = section.querySelector('[data-valuation-ptl][value="20"]') || radios[0];
                        picked.checked = true;
                    } else if (!ptlToggle.checked) {
                        radios.forEach(function (radio) { radio.checked = false; });
                        picked = radios[0];
                    }
                    paintPriorTotalLoss();
                    if (picked) {
                        // A change to the Case form: the frame commits it.
                        picked.dispatchEvent(new Event('change', { bubbles: true }));
                    }
                });
            }

            // The card the Engineer last decided on: the last card clicked, or
            // the last Get valuation pressed. A lookup's answer chooses its
            // card only while that card is still the decision.
            var lastDecision = null;

            // Use a card: choose it as the basis and mark the decision for the
            // Save. A card with no retail has no figure to use, so it says so
            // on its own card instead.
            function use(card) {
                lastDecision = card;
                if (!useInput) {
                    return;
                }
                var retail = parseFloat(shown(card, '[data-valuation-retail]', 'data-retail'));
                if (!(retail > 0)) {
                    needsRetail(card, true);
                    return;
                }
                needsRetail(card, false);
                if (card === chosenCard() && !useInput.disabled) {
                    return;
                }
                clearUse();
                var radio = card.querySelector('[data-valuation-basis]');
                var title = card.querySelector('h3');
                if (radio) {
                    // A recorded card is chosen by its identity.
                    radio.checked = true;
                } else {
                    // A card typed in this edit has no identity yet: the Save
                    // is told its source, and no recorded card is the basis.
                    section.querySelectorAll('[data-valuation-basis]').forEach(function (other) {
                        other.checked = false;
                    });
                    if (sourceInput) {
                        sourceInput.value = card.getAttribute('data-valuation-source-card') || '';
                        sourceInput.disabled = false;
                    }
                }
                markChosen(card, radio ? radio.getAttribute('data-source-name') : (title ? title.textContent : null));
                useInput.disabled = false;
                remember();
                // The decision is a change to the Case form: the frame commits
                // it, and the calculation follows the new basis.
                useInput.dispatchEvent(new Event('input', { bubbles: true }));
            }

            section.addEventListener('change', function (event) {
                var control = event.target;
                if (control && control.matches && control.matches('[data-valuation-basis]') && control.checked) {
                    // A Basis radio reached from the keyboard is the same decision.
                    use(control.closest('[data-valuation-card]'));
                    return;
                }
                if (!belongs(control)) {
                    return;
                }
                if (control.matches('[data-preset-toggle]') || control.matches('#f-valuation-vat')) {
                    paintAdditions();
                }
                remember();
                if (stillTyping(control)) {
                    return;
                }
                schedule();
            });
            section.addEventListener('pegasus:carried-forward', function (event) {
                if (event.target === savedInput) { paintSaved(true); }
            });
            section.addEventListener('input', function (event) {
                var typed = event.target;
                if (typed && typed.matches && typed.matches('[data-valuation-value="engineer"]')) {
                    // Typed or filled: the recorded source's word stands only
                    // beside the recorded calculation's own figure.
                    paintSaved(false);
                    if (event.isTrusted) {
                        // Typed over by the Engineer: that figure is their own,
                        // so the decision to use the calculated one is withdrawn.
                        lastProposal = null;
                        clearUse();
                    }
                    return;
                }
                if (belongs(typed)) {
                    // A name or an amount typed into a row is the decision
                    // to apply it; unticking stays a click.
                    var row = typed.closest('[data-valuation-add]');
                    var toggle = row ? row.querySelector('[data-preset-toggle]') : null;
                    if (toggle && typed !== toggle && event.isTrusted && typed.value !== '' && !toggle.checked) {
                        toggle.checked = true;
                        paintAdditions();
                    }
                    remember();
                    if (stillTyping(typed)) {
                        return;
                    }
                    schedule();
                    return;
                }
                if (typed && typed.matches && typed.matches('[data-valuation-retail]')) {
                    // A retail typed into a card answers its "enter the retail" sentence.
                    if (parseFloat(typed.value) > 0) { needsRetail(typed.closest('[data-valuation-card]'), false); }
                }
                // A figure typed on a card valued only as it stands today is
                // the current month's: its greyed month box follows.
                if (typed && typed.matches
                    && (typed.matches('[data-valuation-retail]') || typed.matches('[data-valuation-trade]'))) {
                    var monthToday = typed.closest('[data-valuation-card]');
                    monthToday = monthToday && monthToday.querySelector('[data-valuation-month-today]');
                    if (monthToday) { monthToday.value = monthToday.getAttribute('data-valuation-month-today'); }
                }
                // A figure typed into the chosen card is the basis figure now.
                if (typed && typed.matches
                    && (typed.matches('[data-valuation-retail]') || typed.matches('[data-valuation-trade]'))
                    && typed.closest('[data-valuation-card]') === chosenCard()) {
                    schedule();
                }
            });
            // A Get valuation pressed is a decision on its card, kept until the
            // answer comes or a later decision replaces it. Seen on the way
            // down: the button's own handler takes its content over for the
            // busy state, after which the target no longer sits in the button.
            section.addEventListener('click', function (event) {
                var get = event.target.closest && event.target.closest('[data-valuation-get]');
                if (get) { lastDecision = get.closest('[data-valuation-card]'); }
            }, true);
            // Get valuation filled a card. An answer with a retail chooses the
            // card while it is still the Engineer's last decision; a
            // refilled basis card re-runs the calculation either way.
            section.addEventListener('pegasus:valuation-filled', function (event) {
                var card = event.target.closest('[data-valuation-card]');
                if (!card) { return; }
                var retail = parseFloat(shown(card, '[data-valuation-retail]', 'data-retail'));
                if (card === lastDecision && retail > 0) { use(card); }
                if (card === chosenCard()) { schedule(); }
            });
            // The whole card is the target; only its own buttons and links do
            // something else. A click into a box of a card with no retail is
            // the Engineer about to type one, so it only focuses the box.
            section.querySelectorAll('[data-valuation-card]').forEach(function (card) {
                card.addEventListener('click', function (event) {
                    var target = event.target;
                    // A pressed button's own content is taken over by the busy
                    // state before the click reaches the card, so a target no
                    // longer in the card was a button's.
                    if (!target.closest || !card.contains(target) || target.closest('button, a')) {
                        return;
                    }
                    if (target.closest('input') && !(parseFloat(shown(card, '[data-valuation-retail]', 'data-retail')) > 0)) {
                        return;
                    }
                    use(card);
                });
                card.addEventListener('keydown', function (event) {
                    if (event.target !== card || (event.key !== 'Enter' && event.key !== ' ' && event.key !== 'Spacebar')) {
                        return;
                    }
                    event.preventDefault();
                    use(card);
                });
            });

            // The claimant's VAT position is the Claim section's control. The
            // calculation uses it as the form holds it, and a registered
            // claimant never has a commercial addition.
            var vatSelect = document.querySelector('select[name="' + VAT_FIELD + '"]');
            if (vatSelect && vatSelect.dataset.valuationVatBound !== 'true') {
                vatSelect.dataset.valuationVatBound = 'true';
                vatSelect.addEventListener('change', function () {
                    if (!section.isConnected) { return; }
                    var addVat = section.querySelector('[data-valuation-vat-wrap] input[type="checkbox"]');
                    if (addVat) {
                        var registered = vatSelect.value === 'true';
                        addVat.disabled = registered;
                        if (registered) { addVat.checked = false; }
                        paintAdditions();
                        remember();
                    }
                    schedule();
                });
            }

            putBack();
            paintAdditions();
            paintPriorTotalLoss();
            section.querySelectorAll('[data-valuation-source-card]').forEach(sayAgain);
            if (said && said.preview && host) {
                if (said.preview.recorded === recorded() && !host.querySelector('[data-valuation-error]')) {
                    host.innerHTML = said.preview.html;
                    paintAmounts(null);
                } else {
                    said.preview = null;
                }
            }
            rows('[data-valuation-other]').forEach(function (row) {
                row.pegasusCounts = otherState(row).counts;
            });
        });

        // Get valuation (23 September 2026): the source's figures come back as
        // JSON and fill the card's boxes, which belong to the Case form, so no
        // form is submitted, the page is not redrawn and nothing unsaved is put
        // at risk; the Case save records the card. An answer with a retail is
        // the decision to use the card: the
        // section chooses it as a click would. A source with no working
        // provider, or a refused request, shows the card's own notice. A source
        // known to have no provider offers no button at all.
        root.querySelectorAll('[data-valuation-get]').forEach(function (button) {
            if (button.dataset.valuationGetBound === 'true') {
                return;
            }
            button.dataset.valuationGetBound = 'true';
            button.addEventListener('click', function (event) {
                event.preventDefault();
                var card = button.closest('[data-valuation-entry]');
                var caseForm = document.getElementById('case-edit-form');
                var url = button.getAttribute('data-valuation-url');
                if (!card || !caseForm || !url || button.hasAttribute('data-busy')) {
                    return;
                }
                var notice = card.querySelector('[data-valuation-notice]');
                var authority = ['__RequestVerificationToken', 'id', 'expectedVersion', 'operationKey', 'editLeaseToken'];
                var body = caseFields(function (name) { return authority.indexOf(name) >= 0; });
                var month = card.querySelector('[data-valuation-entry-month]');
                if (month) {
                    body.append('guideMonth', month.value);
                }
                showNotice(notice, false);
                if (window.pegasusBusy) { window.pegasusBusy.start(button); }
                var done = false;
                fetch(url, {
                    method: 'POST',
                    body: body,
                    credentials: 'same-origin',
                    headers: { 'X-Requested-With': 'fetch', 'Accept': 'application/json' }
                }).then(function (response) {
                    return response.json().catch(function () { return { status: 'refused' }; });
                }).then(function (answer) {
                    if (answer && answer.status === 'ok') {
                        fill(card, '[data-valuation-retail]', answer.retail);
                        fill(card, '[data-valuation-trade]', answer.trade);
                        fill(card, '[data-valuation-entry-month]', answer.guideMonth);
                        // The section chooses the card while it is the last
                        // decision, and the calculation follows the new
                        // figures. The Engineer's Value box is left as it
                        // stands until that calculation lands.
                        card.dispatchEvent(new CustomEvent('pegasus:valuation-filled', { bubbles: true }));
                        done = true;
                        return;
                    }
                    // A source that cannot value the vehicle (its age, or no
                    // data for its registration) says so as information:
                    // nothing is broken (operator, 2 and 9 October 2026).
                    if (answer && answer.status === 'not_valued') {
                        showNotice(notice, true, answer.message, 'info');
                        return;
                    }
                    showNotice(notice, true, answer && answer.status === 'refused' ? answer.message : null);
                }).catch(function () {
                    showNotice(notice, true, null);
                }).then(function () {
                    if (window.pegasusBusy) { window.pegasusBusy.end(button, { done: done }); }
                });
            });
        });
    }

    // A fetched figure is typed into its box as if by hand: the input event
    // marks the Case form as changed, so the Case save records it.
    function fill(card, selector, value) {
        var box = card.querySelector(selector);
        if (!box || value === undefined || value === null) {
            return;
        }
        box.value = String(value);
        box.dispatchEvent(new Event('input', { bubbles: true }));
    }

    // The card's notice: the approved unavailable sentence, or a refusal's own
    // words in its place when the server gave some. A source known to have no
    // provider keeps its notice standing, and it returns to the sentence when
    // the words go. A connected source's notice is a danger notice unless the
    // tone says the words are information.
    function showNotice(notice, visible, message, tone) {
        if (!notice) {
            return;
        }
        var standing = notice.hasAttribute('data-valuation-not-connected');
        if (!standing) {
            notice.classList.toggle('notice--info', tone === 'info');
            notice.classList.toggle('notice--danger', tone !== 'info');
        }
        var unavailable = notice.querySelector('[data-valuation-unavailable]');
        var refused = notice.querySelector('[data-valuation-refused]');
        if (refused) {
            refused.textContent = message || '';
            refused.hidden = !message;
        }
        if (unavailable) {
            unavailable.hidden = !!message;
        }
        if (visible) {
            notice.setAttribute('role', 'alert');
        } else {
            notice.removeAttribute('role');
        }
        notice.hidden = standing ? false : !visible;
        var card = notice.closest('[data-valuation-source-card]');
        var entry = cardSaid(card);
        if (entry) { entry.notice = visible ? { message: message || null, tone: tone || null, figures: figures(card) } : null; }
    }

    bind(document);
    (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bind);
})();


// --- estimate -----------------------------------------------------------------
// --- Estimate (v26 § Estimate) --------------------------------------------------
// The grid's trailing blank line, the full-screen presentation toggle, the VAT
// override reset and the Send to AI target output. Every control is a real
// form field; the phantom row posts under the same names and the save drops
// it while it stays blank. Root-scoped binders so a lazily mounted or swapped
// section joins.
(function () {
    'use strict';

    // Which VAT categories a repairer status charges by default — the same
    // table as EstimateVatPolicy.DefaultFor, read only to show the Overridden
    // chip and to put the boxes back; Core still decides on Save
    // (EstimateVatPolicy.Revised).
    var vatDefaults = {
        Registered: ['Labour', 'Parts', 'Materials', 'Specialist'],
        NotRegistered: ['Parts', 'Materials'],
        Unknown: []
    };

    // Full screen is the operator's, not one drawing of the section's: a
    // redrawn Repair Spec (Glass's return, a spec tab, a catch up) opens as
    // the one it replaced, at the same place.
    var expanded = false;
    var expandedTop = 0;
    // How many times a landed commit has given the lines new ids. A line
    // put back once this has moved on since its removal no longer names a
    // line the Case has.
    var lineIdentities = 0;

    function bindGrid(form) {
        var body = form.querySelector('[data-estimate-grid-body]');
        var template = form.querySelector('[data-estimate-line-template]');
        if (!body || !template) {
            return;
        }

        function rowCount() {
            return body.querySelectorAll('tr[data-estimate-line]').length;
        }

        function appendPhantom() {
            if (body.querySelector('tr[data-estimate-phantom]')) {
                return;
            }
            var fragment = template.content.cloneNode(true);
            var row = fragment.querySelector('tr');
            if (!row) {
                return;
            }
            body.appendChild(row);
        }

        // Typing into the blank line makes it a real line and a fresh blank
        // line appears beneath it. The remove button's value is the row's
        // index, which is what the EditLine handler reads.
        body.addEventListener('input', function (event) {
            var row = event.target.closest('tr[data-estimate-phantom]');
            if (!row || !body.contains(row)) {
                return;
            }
            row.classList.remove('phantom');
            row.removeAttribute('data-estimate-phantom');
            row.setAttribute('data-estimate-line', '');
            var remove = row.querySelector('button[name="removeLine"]');
            if (remove) {
                remove.value = String(rowCount() - 1);
            }
            var quantity = row.querySelector('input[name="lineQuantity"]');
            var operation = row.querySelector('select[name="lineOperation"]');
            if (quantity && !quantity.value && operation && operation.value === 'Replace') {
                quantity.value = '1';
            }
            appendPhantom();
        });

        // Columns by line type (v38 P1): the Type chooses which cells draw a
        // box; a cell the type does not price reads as a dash until a value
        // sits in it, and a value is never cleared. The option carries Core's
        // map; each cell names its column.
        function paintColumns(row) {
            var operation = row.querySelector('select[name="lineOperation"]');
            var option = operation ? operation.options[operation.selectedIndex] : null;
            var priced = option ? parseInt(option.getAttribute('data-cols') || '0', 10) : 0;
            row.querySelectorAll('td[data-col]').forEach(function (cell) {
                var column = parseInt(cell.getAttribute('data-col'), 10);
                var input = cell.querySelector('input');
                var has = input && input.value !== '';
                cell.classList.toggle('na', (priced & column) !== column && !has);
            });
        }
        body.addEventListener('change', function (event) {
            if (event.target.matches('select[name="lineOperation"]')) {
                var row = event.target.closest('tr');
                var quantity = row.querySelector('input[name="lineQuantity"]');
                if (quantity && !quantity.value && event.target.value === 'Replace') {
                    quantity.value = '1';
                }
                paintColumns(row);
            }
        });
        body.querySelectorAll('tr').forEach(paintColumns);
        var observer = new MutationObserver(function (records) {
            records.forEach(function (record) {
                record.addedNodes.forEach(function (node) {
                    if (node.nodeType === 1 && node.matches('tr')) { paintColumns(node); }
                });
            });
        });
        observer.observe(body, { childList: true });

        // Every save writes the spec's lines afresh, so a landed commit's
        // answer carries each line's new id by the row it was posted from, and
        // the rows the operator keeps typing in take it here: the next commit
        // names lines the Case still has. Rows added since sit after the ones
        // the commit posted, so the indexes it answers with still hold.
        var identitiesHost = form.closest('[data-estimate-section]') || form;
        identitiesHost.addEventListener('pegasus:carried-forward', function (event) {
            var carrier = event.target;
            if (!carrier || !carrier.matches) {
                return;
            }
            // A new spec's first commit created it: the editor posts its id
            // from now on, and the address names it, so the catch up that
            // follows draws the saved spec rather than a blank new one.
            if (carrier.matches('[data-estimate-written]')) {
                if (!carrier.value) {
                    return;
                }
                var posted = form.querySelector('input[name="estimateId"]');
                if (posted && posted.value !== carrier.value) {
                    posted.value = carrier.value;
                    var address = new URL(window.location.href);
                    address.searchParams.set('estimate', carrier.value);
                    window.history.replaceState(window.history.state, '', address.toString());
                }
                return;
            }
            if (!carrier.matches('[data-estimate-line-ids]')) {
                return;
            }
            var postedRows = event.detail && event.detail.estimateRows ? event.detail.estimateRows : null;
            var emptied = !carrier.value && event.detail && event.detail.written && postedRows && !postedRows.length;
            if (!carrier.value && !emptied) {
                return;
            }
            lineIdentities += 1;
            var sourceRows = postedRows || Array.prototype.slice.call(body.querySelectorAll('tr[data-estimate-line]'));
            var assigned = [];
            if (carrier.value) {
                carrier.value.split(' ').forEach(function (entry) {
                    var parts = entry.split(':');
                    var row = sourceRows[parseInt(parts[0], 10)];
                    var identity = row ? row.querySelector('input[name="lineId"]') : null;
                    if (identity && parts[1]) {
                        identity.value = parts[1];
                        assigned.push(row);
                    }
                });
            }
            if (postedRows) {
                body.querySelectorAll('tr[data-estimate-line]').forEach(function (row) {
                    if (assigned.indexOf(row) < 0) {
                        var identity = row.querySelector('input[name="lineId"]');
                        if (identity) { identity.value = ''; }
                    }
                });
            }
        });

        // The no-script Add line posts a redraw; with script a line is one
        // keystroke away already, so Add line just focuses the blank line.
        var add = form.querySelector('[data-estimate-add-line]');
        if (add) {
            add.addEventListener('click', function (event) {
                var phantom = body.querySelector('tr[data-estimate-phantom]');
                if (!phantom) {
                    return;
                }
                event.preventDefault();
                var description = phantom.querySelector('input[name="lineDescription"]');
                if (description) {
                    description.focus();
                }
            });
        }

        // The editor's controls belong to the Case form; the save drops a
        // blank line, so the phantom row posts as nothing.
        function renumber() {
            body.querySelectorAll('tr[data-estimate-line] button[name="removeLine"]').forEach(function (button, index) {
                button.value = String(index);
            });
            // The frame listens for input on the Case form's controls: a
            // removed line is a change of the spec, committed after the idle.
            form.querySelector('input[name="estimateId"]').dispatchEvent(new Event('input', { bubbles: true }));
            appendPhantom();
        }
        body.pegasusRenumber = renumber;

        // A removed line, or all of them, can be put back for eight seconds
        // (v28 P16): the toast carries the one Undo. The removal may have
        // saved meanwhile and the Repair Spec been drawn afresh, so the rows
        // go back into the grid the page has now, at their place or else
        // above the blank line, unless it shows another spec. Once a save
        // has written the lines afresh, a row put back names no line the
        // Case still has, so it goes back as a new line.
        function restoreLines(rows, at, since) {
            var grid = body.isConnected ? body : document.querySelector('[data-estimate-grid-body]');
            var host = grid ? grid.closest('[data-estimate-form]') : null;
            var spec = host ? host.querySelector('input[name="estimateId"]') : null;
            var was = form.querySelector('input[name="estimateId"]');
            if (!grid || !spec || (was.value && spec.value && was.value !== spec.value)) { return; }
            // A removal the Case refused leaves its line in the Case, and the
            // catch up that followed drew it again: a row whose id the grid
            // already holds is there once, so Undo puts nothing back for it.
            // A removal that saved wrote every line afresh, so no id of the
            // rows taken out is on the page.
            var present = {};
            grid.querySelectorAll('tr[data-estimate-line] input[name="lineId"]').forEach(function (identity) {
                if (identity.value) { present[identity.value] = true; }
            });
            rows = rows.filter(function (row) {
                var identity = row.querySelector('input[name="lineId"]');
                return !(identity && identity.value && present[identity.value]);
            });
            if (!rows.length) { return; }
            if (grid !== body || since !== lineIdentities) {
                rows.forEach(function (row) {
                    var identity = row.querySelector('input[name="lineId"]');
                    if (identity) { identity.value = ''; }
                });
            }
            var before = (at === null ? null : grid.querySelectorAll('tr[data-estimate-line]')[at]) || grid.querySelector('tr[data-estimate-phantom]');
            rows.forEach(function (row) { grid.insertBefore(row, before); });
            (grid.pegasusRenumber || renumber)();
        }
        var undoLabel = (form.querySelector('[data-estimate-delete-all]') || {}).getAttribute
            ? form.querySelector('[data-estimate-delete-all]').getAttribute('data-undo-label') || 'Undo'
            : 'Undo';
        function undoToast(text, restore) {
            window.pegasusUndoToast(text, undoLabel, restore);
        }

        body.addEventListener('click', function (event) {
            var remove = event.target.closest('button[name="removeLine"]');
            if (!remove) { return; }
            event.preventDefault();
            var row = remove.closest('tr');
            var at = Array.prototype.indexOf.call(body.querySelectorAll('tr[data-estimate-line]'), row);
            var since = lineIdentities;
            row.remove();
            renumber();
            undoToast(form.getAttribute('data-line-removed-label') || 'Line removed', function () {
                restoreLines([row], at, since);
            });
        });

        var deleteAll = form.querySelector('[data-estimate-delete-all]');
        var confirmDialog = document.querySelector('[data-dialog="delete-lines-dialog"]');
        if (deleteAll && confirmDialog) {
            var pendingDeleteRows = null;
            var yes = confirmDialog.querySelector('[data-delete-lines-confirm]');
            if (yes) {
                yes.addEventListener('click', function () {
                    var rows = pendingDeleteRows;
                    pendingDeleteRows = null;
                    if (!rows) { return; }
                    var since = lineIdentities;
                    rows.forEach(function (row) { row.remove(); });
                    renumber();
                    undoToast(rows.length + ' ' + (form.getAttribute('data-lines-removed-label') || 'lines removed'), function () {
                        restoreLines(rows, null, since);
                    });
                });
            }
            deleteAll.addEventListener('click', function (event) {
                event.preventDefault();
                var rows = Array.prototype.slice.call(body.querySelectorAll('tr[data-estimate-line]'));
                if (!rows.length) {
                    return;
                }
                var count = confirmDialog.querySelector('[data-delete-lines-count]');
                if (count) { count.textContent = String(rows.length); }
                pendingDeleteRows = rows;
                confirmDialog.pegasusOpen(deleteAll);
            });
        }

        appendPhantom();
    }

    // Target % of value (v28 P34): the browser carries only scaling intent.
    // Core owns the Engineer's Value, floors and all monetary arithmetic.
    // Moving the slider previews (issue 897): Core scales and totals the spec
    // as the editor holds it, and the changed cells show its figures in amber,
    // read-only, with the rollup and the readout following. Any submit puts
    // the cells back first, so a Save records the spec as edited; only Apply
    // records a scaled spec.
    var scalePreview = null;
    document.addEventListener('submit', function () {
        if (scalePreview) { scalePreview(); }
    }, true);
    function bindScale(form) {
        var bar = form.querySelector('[data-estimate-scale]');
        if (!bar) {
            return;
        }
        var range = bar.querySelector('[data-scale-range]');
        var percent = bar.querySelector('[data-scale-percent]');
        var apply = bar.querySelector('[data-scale-apply]');
        if (!range || !percent) {
            return;
        }
        var initial = percent.value || range.max;
        percent.value = initial;
        range.value = initial;
        // Apply stands once the target moves, until Remove scaling puts it
        // back; Remove scaling while a preview is shown, or while a scaling
        // is in force (v38 P6).
        var remove = bar.querySelector('[data-scale-remove]');
        var scaledAlready = !!bar.querySelector('[data-estimate-scaled]');
        function reveal() {
            if (apply) { apply.hidden = false; }
            if (remove) { remove.hidden = false; }
        }
        var section = form.closest('[data-estimate-section]') || form;
        var url = bar.getAttribute('data-scale-preview-url');
        var read = bar.querySelector('[data-scale-read]');
        var idle = read ? read.getAttribute('data-scale-idle') || '' : '';
        var chip = bar.querySelector('[data-scale-preview]');
        var floors = [bar.querySelector('[data-scale-floor-rate]'), bar.querySelector('[data-scale-floor-price]')];
        var timer = null;
        var inFlight = null;
        // What the preview changed, to put back: each cell's value and
        // read-only state, and each rollup figure.
        var shown = null;

        function field(name) {
            return Array.prototype.slice.call(section.querySelectorAll('input[name="' + name + '"][form="case-edit-form"]'));
        }
        function end() {
            window.clearTimeout(timer);
            // Cleared too, so Remove scaling posts once no preview stands.
            timer = null;
            if (inFlight) { inFlight.abort(); inFlight = null; }
            if (shown) {
                shown.cells.forEach(function (cell) {
                    cell.input.value = cell.value;
                    cell.input.readOnly = cell.readOnly;
                    cell.input.classList.remove('is-previewed');
                });
                shown.figures.forEach(function (figure) { figure.node.textContent = figure.text; });
                shown = null;
            }
            if (read) { read.textContent = idle; }
            if (chip) { chip.hidden = true; }
            if (remove) { remove.hidden = !scaledAlready; }
            if (scalePreview === end) { scalePreview = null; }
        }
        // Remove scaling while previewing drops the preview and puts the
        // target back (the reference's scaleOff); with a scaling in force it
        // posts the removal. Any other end (a submit, a failed preview) keeps
        // the target and Apply, so Apply posts the target as previewed.
        if (remove) {
            remove.addEventListener('click', function (event) {
                if (shown || timer) {
                    event.preventDefault();
                    end();
                    if (apply) { apply.hidden = true; }
                    percent.value = initial;
                    range.value = initial;
                }
            });
        }
        // The request carries the spec as edited, never as previewed.
        function body() {
            var caseForm = document.getElementById('case-edit-form');
            var previewed = shown ? shown.cells.map(function (cell) {
                var value = cell.input.value;
                cell.input.value = cell.value;
                return value;
            }) : null;
            var data = new FormData(caseForm);
            if (previewed) {
                shown.cells.forEach(function (cell, index) { cell.input.value = previewed[index]; });
            }
            data.set('targetPercent', percent.value);
            data.set('floorRate', floors[0] ? floors[0].value : '');
            data.set('floorPrice', floors[1] ? floors[1].value : '');
            return data;
        }
        function paint(result) {
            if (!shown) {
                shown = { cells: [], figures: [] };
                field('linePartPounds').concat(field('lineMaterials'), field('estimateLabourRate')).forEach(function (input) {
                    shown.cells.push({ input: input, value: input.value, readOnly: input.readOnly });
                    input.readOnly = true;
                });
                section.querySelectorAll('[data-rollup]').forEach(function (node) {
                    shown.figures.push({ node: node, text: node.textContent });
                });
                scalePreview = end;
            }
            function set(input, value) {
                if (!input) { return; }
                var original = shown.cells.filter(function (cell) { return cell.input === input; })[0];
                if (!original) {
                    // A line typed in since the preview began.
                    original = { input: input, value: input.value, readOnly: input.readOnly };
                    shown.cells.push(original);
                    input.readOnly = true;
                }
                input.value = value === null ? '' : value;
                input.classList.toggle('is-previewed', Number(input.value) !== Number(original.value));
            }
            var prices = field('linePartPounds');
            var materials = field('lineMaterials');
            result.lines.forEach(function (line) {
                set(prices[line.row], line.price);
                set(materials[line.row], line.materials);
            });
            set(field('estimateLabourRate')[0], result.labourRate);
            // The rate bar shows the scaled rate as the box figure (v38 P5).
            set(section.querySelector('[data-rate-display]'), result.labourRate);
            shown.figures.forEach(function (figure) {
                var text = result.rollup[figure.node.getAttribute('data-rollup')];
                if (typeof text === 'string') { figure.node.textContent = text; }
            });
            if (read) { read.textContent = result.readout; }
            if (chip) { chip.hidden = false; }
            // The spec as edited sets the slider's top: scaling only lowers
            // prices (operator, 8 October 2026). A target left above it
            // comes down to it and is previewed there.
            if (result.ceiling) {
                range.max = result.ceiling;
                percent.max = result.ceiling;
                if (Number(percent.value) > Number(result.ceiling)) {
                    percent.value = result.ceiling;
                    range.value = result.ceiling;
                    schedule();
                }
            }
        }
        function preview() {
            var caseForm = document.getElementById('case-edit-form');
            if (!url || !caseForm) {
                return;
            }
            if (inFlight) { inFlight.abort(); }
            var request = new AbortController();
            inFlight = request;
            fetch(url, {
                method: 'POST',
                body: body(),
                credentials: 'same-origin',
                headers: { 'X-Requested-With': 'fetch', 'Accept': 'application/json' },
                signal: request.signal
            }).then(function (response) {
                if (!response.ok) {
                    throw new Error('scale preview: ' + response.status);
                }
                return response.json();
            }).then(function (result) {
                if (inFlight !== request) { return; }
                inFlight = null;
                if (result.status === 'ok') { paint(result); } else { end(); }
            }).catch(function () {
                // A replaced request is the newer one's to settle; any other
                // failure leaves the spec as edited, and Apply still asks Core.
                if (inFlight !== request) { return; }
                end();
            });
        }
        function schedule() {
            window.clearTimeout(timer);
            // A submit from here on cancels the preview on its way.
            scalePreview = end;
            timer = window.setTimeout(preview, 250);
        }
        range.addEventListener('input', function () {
            percent.value = range.value;
            reveal();
            schedule();
        });
        percent.addEventListener('input', function () {
            range.value = percent.value;
            reveal();
            schedule();
        });
        // The agreed sum previews the scaling to its own share (v38 P4).
        bar.pegasusPreviewPercent = function (value) {
            var bounded = Math.min(Number(range.max), Math.max(Number(range.min), value));
            percent.value = bounded.toFixed(1);
            range.value = percent.value;
            reveal();
            schedule();
        };
        floors.forEach(function (input) {
            if (input) {
                input.addEventListener('input', function () { if (shown) { schedule(); } });
            }
        });
        // A header change while previewing (VAT, discounts) is previewed too.
        section.addEventListener('change', function (event) {
            if (shown && !bar.contains(event.target)) { schedule(); }
        });
        // So is a line removed or put back: the grid announces it on the
        // spec's own estimateId (renumber), which no change event carries.
        form.addEventListener('input', function (event) {
            if (shown && event.target.name === 'estimateId') { schedule(); }
        });
    }

    // Contract repair (v28 P35): the tick is the outcome in Decisions; ticking
    // seeds the agreed sum from the specification, a different sum sets the
    // scaling target.
    // The bar's partners are Decisions' own controls, in another section.
    // That section is drawn again after a save while this one may stay as
    // it is, so the partners are found as they are used, and heard by one
    // listener on the document, added once, that answers to whichever bar
    // is current. A control held from when the bar was bound would be one
    // no longer on the page, and a sum the bar wrote to it would be sent
    // nowhere. The listener captures, so the bar has filled the sum before
    // the commit that the same event starts reads the form.
    var contractBar = null;
    ['input', 'change'].forEach(function (name) {
        document.addEventListener(name, function (event) {
            var bar = contractBar;
            if (!bar || !bar.host.isConnected || !event.target || !event.target.id) { return; }
            if (name === 'input' && event.target.id === bar.sumId) { bar.sumTyped(); }
            if (name === 'change' && event.target.id === bar.outcomeId) { bar.outcomeChosen(); }
        }, true);
    });
    function bindContract(form) {
        var bar = form.querySelector('[data-estimate-contract]');
        if (!bar) {
            return;
        }
        var tick = bar.querySelector('[data-contract-agreed]');
        var sumId = bar.getAttribute('data-estimate-contract-sum-control') || '';
        var outcomeId = bar.getAttribute('data-estimate-outcome-control') || '';
        function sum() { return sumId ? document.getElementById(sumId) : null; }
        function outcome() { return outcomeId ? document.getElementById(outcomeId) : null; }
        var read = bar.querySelector('[data-contract-sum-read]');
        var box = bar.querySelector('[data-contract-sum]');
        var rescale = bar.querySelector('[data-contract-rescale]');
        var scaleBar = form.querySelector('[data-estimate-scale]');
        var engineerValue = scaleBar ? parseFloat(scaleBar.getAttribute('data-scale-engineer-value') || '') : NaN;
        var grossCell = form.querySelector('[data-estimate-gross]');
        var opened = outcome();
        var previous = opened && opened.value !== 'contract_repair' ? opened.value : 'repairable';
        function gross() { return grossCell ? (parseFloat((grossCell.textContent || '').replace(/[^0-9.]/g, '')) || 0) : 0; }
        // The bar's own box mirrors Decisions' cell (one Case field); typing
        // in it previews the scaling to the sum, as the slider does.
        function previewSum() {
            var agreed = box ? parseFloat(box.value) : NaN;
            if (!scaleBar || !scaleBar.pegasusPreviewPercent || !(engineerValue > 0) || !(agreed > 0)) { return; }
            scaleBar.pegasusPreviewPercent(agreed / engineerValue * 100);
        }
        if (box) {
            box.addEventListener('input', function () {
                var partner = sum();
                if (partner) {
                    partner.value = box.value;
                    partner.dispatchEvent(new Event('input', { bubbles: true }));
                }
                if (Number(box.value) > 0 && Math.abs(Number(box.value) - gross()) > 0.5) { previewSum(); }
            });
        }
        if (rescale) {
            rescale.addEventListener('click', function () {
                var partner = sum();
                if (box && partner && !box.value && partner.value) { box.value = partner.value; }
                previewSum();
            });
        }
        function setOutcome(contract) {
            var chosen = outcome();
            if (!chosen) { return; }
            var wanted = contract ? 'contract_repair' : previous;
            if (chosen.value !== wanted) {
                chosen.value = wanted;
                chosen.dispatchEvent(new Event('input', { bubbles: true }));
                chosen.dispatchEvent(new Event('change', { bubbles: true }));
            }
        }
        if (tick) {
            tick.addEventListener('change', function () {
                var partner = sum();
                var chosen = outcome();
                if (tick.checked) {
                    if (chosen && chosen.value !== 'contract_repair') { previous = chosen.value; }
                    if (partner && !partner.value && gross() > 0) { partner.value = gross().toFixed(2); partner.dispatchEvent(new Event('input', { bubbles: true })); }
                    setOutcome(true);
                } else {
                    if (partner) { partner.value = ''; partner.dispatchEvent(new Event('input', { bubbles: true })); }
                    setOutcome(false);
                }
                paintSum();
            });
        }
        function paintSum() {
            var partner = sum();
            var chosen = outcome();
            var agreed = partner ? parseFloat(partner.value) : NaN;
            if (box) {
                box.disabled = !(chosen ? chosen.value === 'contract_repair' : tick && tick.checked);
                if (document.activeElement !== box) { box.value = partner && partner.value ? partner.value : ''; }
            }
            if (!read) { return; }
            read.textContent = isNaN(agreed) || !partner || !partner.value ? '—' : '£' + agreed.toLocaleString('en-GB', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
        }
        contractBar = {
            host: bar,
            sumId: sumId,
            outcomeId: outcomeId,
            sumTyped: function () {
                var partner = sum();
                var chosen = outcome();
                if (chosen && partner && Number(partner.value) > 0 && chosen.value !== 'contract_repair') {
                    previous = chosen.value;
                    setOutcome(true);
                }
                paintSum();
            },
            outcomeChosen: function () {
                var partner = sum();
                var chosen = outcome();
                if (!chosen) { return; }
                var is = chosen.value === 'contract_repair';
                if (tick) { tick.checked = is; }
                if (is) {
                    if (partner && !partner.value && gross() > 0) { partner.value = gross().toFixed(2); }
                } else {
                    previous = chosen.value;
                    if (partner) { partner.value = ''; }
                }
                paintSum();
            }
        };
    }

    // Compare (v28 P19): choosing From and To reloads the dialog with both.
    function bindCompare(section) {
        var form = section.querySelector('[data-estimate-compare-form]');
        if (!form) {
            return;
        }
        form.querySelectorAll('select').forEach(function (select) {
            select.addEventListener('change', function () {
                var from = form.querySelector('[name="from"]').value, to = form.querySelector('[name="to"]').value;
                if (from && to && from !== to) { form.requestSubmit(); }
            });
        });
        var go = form.querySelector('[data-estimate-compare-go]');
        if (go) { go.hidden = true; }
    }

    // Print comparison sheet (v38 P2): the dialog alone, lifted to the body
    // for the print and put back after.
    function bindComparePrint(root) {
        root.querySelectorAll('[data-compare-print]').forEach(function (button) {
            if (button.dataset.comparePrintBound === 'true') { return; }
            button.dataset.comparePrintBound = 'true';
            button.addEventListener('click', function () {
                var dialog = button.closest('[data-dialog]');
                if (!dialog) { return; }
                var holder = dialog.parentNode;
                var next = dialog.nextSibling;
                document.body.appendChild(dialog);
                document.body.classList.add('is-printing-compare');
                function back() {
                    document.body.classList.remove('is-printing-compare');
                    if (holder) { holder.insertBefore(dialog, next); }
                    window.removeEventListener('afterprint', back);
                }
                window.addEventListener('afterprint', back);
                window.print();
                window.setTimeout(function () { if (document.body.classList.contains('is-printing-compare')) { back(); } }, 1500);
            });
        });
    }

    // Supplementary (v38 P3): Explain shows the statement; Dismiss clears
    // what the spec supplements and folds the panel — the next commit records it.
    function bindSupplementary(form) {
        var panel = form.querySelector('[data-estimate-supplementary]');
        if (!panel) {
            return;
        }
        var explain = panel.querySelector('[data-supp-explain]');
        var statement = panel.querySelector('[data-supplementary-statement-cell]');
        if (explain && statement) {
            explain.addEventListener('change', function () { statement.hidden = !explain.checked; });
        }
        var dismiss = panel.querySelector('[data-supp-dismiss]');
        var of = panel.querySelector('[data-supp-of]');
        if (dismiss && of) {
            dismiss.addEventListener('click', function () {
                of.value = '';
                panel.hidden = true;
                of.dispatchEvent(new Event('input', { bubbles: true }));
            });
        }
    }

    // The labour rate bar (v38 P5; v28 P33, P17): a card segment sets the
    // figure, the uplift adds 15 % to a card's rate and shows its working,
    // and a typed figure is Custom — the card and the uplift let go, Manual
    // shown. The box shows the rate the spec prices at; the hidden field
    // posts the base rate, so a chosen card is kept while the figure is its.
    function bindRate(form) {
        var bar = form.querySelector('[data-estimate-rate]');
        if (!bar) {
            return;
        }
        var cards = Array.prototype.slice.call(bar.querySelectorAll('input[name="selectedRateCard"]'));
        var custom = bar.querySelector('[data-rate-custom]');
        var display = bar.querySelector('[data-rate-display]');
        var hidden = bar.querySelector('[data-rate-input]');
        var uplift = bar.querySelector('[data-uplift]');
        var work = bar.querySelector('[data-rate-work]');
        var manual = bar.querySelector('[data-rate-manual]');
        var factor = parseFloat(bar.getAttribute('data-uplift-factor') || '1.15');
        if (!display || !hidden) {
            return;
        }
        function money(value) { return '\u00a3' + Number(value).toLocaleString('en-GB', { minimumFractionDigits: 2, maximumFractionDigits: 2 }); }
        function chosen() { return cards.filter(function (card) { return card.checked && card.value; })[0] || null; }
        function post() { hidden.dispatchEvent(new Event('input', { bubbles: true })); }
        function paint() {
            var card = chosen();
            var base = card ? parseFloat(card.getAttribute('data-rate')) : parseFloat(hidden.value);
            var lifted = !!uplift && uplift.checked;
            // A recorded uplift on a typed rate, or on a card no longer
            // current or enabled, stands until unticked (the save keeps it).
            if (uplift) { uplift.disabled = !card && !uplift.checked; }
            if (manual) { manual.hidden = !!card; }
            if (!isNaN(base)) {
                display.value = (lifted ? Math.round(base * factor * 100) / 100 : base).toFixed(2);
            }
            if (work) { work.textContent = lifted ? money(base) + ' \u00d7 ' + factor.toFixed(2) + ' =' : ''; }
        }
        cards.forEach(function (card) {
            card.addEventListener('change', function () {
                if (card.value) {
                    hidden.value = card.getAttribute('data-rate') || hidden.value;
                    post();
                } else if (display.value) {
                    // Custom with the card's own figure is still the card
                    // (RetainEditorRate): only a figure that moved is sent.
                    var moved = Number(hidden.value) !== Number(display.value);
                    hidden.value = display.value;
                    if (uplift && uplift.checked) { uplift.checked = false; uplift.dispatchEvent(new Event('change', { bubbles: true })); }
                    if (moved) { post(); }
                    display.focus();
                    display.select();
                }
                paint();
            });
        });
        if (uplift) {
            uplift.addEventListener('change', paint);
        }
        // Typing the figure is Custom: the card and the uplift let go.
        display.addEventListener('input', function () {
            if (display.readOnly) { return; }
            if (custom && !custom.checked) { custom.checked = true; }
            if (uplift && uplift.checked) { uplift.checked = false; uplift.dispatchEvent(new Event('change', { bubbles: true })); }
            hidden.value = display.value;
            post();
            paint();
        });
        paint();
    }

    function bindVat(form) {
        var status = form.querySelector('[data-vat-status]');
        var boxes = Array.prototype.slice.call(form.querySelectorAll('input[data-vat-category]'));
        var chip = form.querySelector('[data-vat-overridden]');
        var reset = form.querySelector('[data-vat-reset]');
        if (!status || !boxes.length) {
            return;
        }
        function defaults(value) {
            return vatDefaults[value] || [];
        }
        function overridden(value) {
            var expected = defaults(value);
            return boxes.some(function (box) {
                return box.checked !== (expected.indexOf(box.getAttribute('data-vat-category')) >= 0);
            });
        }
        function tickDefaults() {
            var expected = defaults(status.value);
            boxes.forEach(function (box) {
                box.checked = expected.indexOf(box.getAttribute('data-vat-category')) >= 0;
            });
        }
        function paint() {
            var over = overridden(status.value);
            if (chip) { chip.hidden = !over; }
            if (reset) { reset.hidden = !over; }
        }
        // Boxes the operator did not choose by hand follow the status: a new
        // status ticks its own categories (issue 898).
        var previous = status.value;
        boxes.forEach(function (box) { box.addEventListener('change', paint); });
        status.addEventListener('change', function () {
            if (status.value !== previous && !overridden(previous)) {
                tickDefaults();
            }
            previous = status.value;
            paint();
        });
        if (reset) {
            reset.addEventListener('click', function () {
                tickDefaults();
                status.dispatchEvent(new Event('change', { bubbles: true }));
            });
        }
        paint();
    }

    function bindExpand(section) {
        var button = section.querySelector('[data-estimate-expand]');
        if (!button) {
            return;
        }
        var use = button.querySelector('use');
        function apply(on) {
            expanded = on;
            section.classList.toggle('is-expanded', on);
            document.body.classList.toggle('has-expanded', on);
            var label = on ? button.getAttribute('data-label-close') : button.getAttribute('data-label-expand');
            button.title = label || '';
            button.setAttribute('aria-label', label || '');
            button.setAttribute('aria-pressed', on ? 'true' : 'false');
            if (use) {
                use.setAttribute('href', window.pegasusUi.iconHref(on ? 'icon-x' : 'icon-external-link'));
            }
        }
        button.addEventListener('click', function () {
            var on = !section.classList.contains('is-expanded');
            apply(on);
            if (on) {
                section.scrollTop = 0;
                expandedTop = 0;
            }
        });
        section.addEventListener('scroll', function () {
            if (section.classList.contains('is-expanded')) {
                expandedTop = section.scrollTop;
            }
        }, { passive: true });
        function onKeydown(event) {
            if (event.key === 'Escape' && section.isConnected && section.classList.contains('is-expanded')) {
                event.preventDefault();
                apply(false);
            }
        }
        document.addEventListener('keydown', onKeydown);
        // A section swapped out of the page must not leave the body expanded,
        // unless the section drawn in its place has taken full screen on.
        var observer = new MutationObserver(function () {
            if (!section.isConnected) {
                if (!document.querySelector('[data-estimate-section].is-expanded')) {
                    document.body.classList.remove('has-expanded');
                }
                document.removeEventListener('keydown', onKeydown);
                observer.disconnect();
            }
        });
        observer.observe(document.body, { childList: true, subtree: true });
        if (expanded) {
            apply(true);
            section.scrollTop = expandedTop;
        }
    }

    function bindRange(root) {
        root.querySelectorAll('input[data-estimate-range]').forEach(function (range) {
            if (range.dataset.estimateRangeBound === 'true') {
                return;
            }
            range.dataset.estimateRangeBound = 'true';
            var output = document.getElementById(range.getAttribute('data-estimate-range-output'));
            var amount = document.getElementById(range.getAttribute('data-estimate-range-amount'));
            var base = Number(range.getAttribute('data-estimate-range-base'));
            function render() {
                if (range.value === '') {
                    if (output) output.textContent = '—';
                    if (amount) amount.textContent = '—';
                    return;
                }
                var percent = Number(range.value);
                if (output) {
                    output.textContent = percent + '%';
                }
                if (amount && Number.isFinite(base) && base > 0) {
                    amount.textContent = Math.round(base * percent / 100).toLocaleString('en-GB', {
                        style: 'currency', currency: 'GBP', minimumFractionDigits: 2, maximumFractionDigits: 2
                    });
                }
            }
            range.addEventListener('input', render);
            render();
        });
    }

    function bind(root) {
        root.querySelectorAll('[data-estimate-section]').forEach(function (section) {
            if (section.dataset.estimateBound === 'true') {
                return;
            }
            section.dataset.estimateBound = 'true';
            bindExpand(section);
            var form = section.querySelector('[data-estimate-form]');
            if (form) {
                bindGrid(form);
                bindVat(form);
                bindRate(form);
                bindScale(form);
                bindContract(form);
                bindSupplementary(form);
            }
            bindCompare(document);
            bindComparePrint(document);
        });
        bindRange(root);
    }

    bind(document);
    (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bind);
})();


// --- report -----------------------------------------------------------------
// --- overview: the claim source select ----------------------------------------
// Choosing another claim source while editing fills the three contact cells
// and its "Notes on every Case" at once, from the option's own data attributes
// (no request); Save records the choice and the server renders the same.
(function () {
    'use strict';

    function bind(root) {
        root.querySelectorAll('[data-claim-source-select]').forEach(function (select) {
            if (select.dataset.claimSourceBound === 'true') {
                return;
            }
            select.dataset.claimSourceBound = 'true';
            var section = select.closest('[data-section="overview"]') || document;
            select.addEventListener('change', function () {
                var option = select.options[select.selectedIndex];
                var notes = option ? option.getAttribute('data-notes') || '' : '';
                section.querySelectorAll('[data-claim-source-contact]').forEach(function (cell) {
                    var contact = option ? option.getAttribute('data-contact-' + cell.getAttribute('data-claim-source-contact')) || '' : '';
                    var input = cell.querySelector('.fi');
                    if (input) {
                        input.value = contact;
                    }
                });
                var cell = section.querySelector('[data-record-notes="claim-source"], [data-record-notes-slot="claim-source"]');
                if (cell) {
                    var text = cell.querySelector('[data-record-notes-text]');
                    if (text) {
                        text.textContent = notes;
                    }
                    cell.hidden = !notes;
                }
            });
        });
    }
    bind(document);
    (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bind);
})();

// --- images: the grid's own acts (v28 P41 drag, typed order) -----------------
// Drag and a typed order both move the tile and write through the order
// controls the preparation binder already owns, so the tile, the viewer and the
// Case Save cannot disagree. The Overview and the Close-up hold places 1 and 2
// by their tags (operator, 7 October 2026): nothing moves them or lands above
// them. A click on the image opens the viewer. A Case with photo links draws
// its images in the links' story: one [data-image-story] block whose tiles
// stand in story order, not report order. There a drop or a typed order changes
// the places the order boxes hold, numbering the report's images again in the
// new sequence, and no tile leaves its story group.
(function () {
    'use strict';

    function bind(root) {
        root.querySelectorAll('[data-image-grid], [data-image-story]').forEach(function (grid) {
            if (grid.dataset.imageGridBound === 'true') {
                return;
            }
            grid.dataset.imageGridBound = 'true';
            var story = grid.hasAttribute('data-image-story');
            var dragging = null;

            var renumbering = false;

            function tileOf(element) {
                return element ? element.closest('[data-image-tile][data-preparation-card]') : null;
            }
            function isFixed(tile) {
                return tile.getAttribute('data-preparation-fixed') === 'true';
            }
            function orderOf(tile) {
                var order = tile.querySelector('[data-preparation-order]');
                var value = order ? Math.floor(Number(order.value)) : 0;
                return value > 0 ? value : Number.MAX_SAFE_INTEGER;
            }
            // The report's images in the order they print: the tiles' order
            // in the grid, or, in a story, the places their order boxes hold,
            // the fixed ones first.
            function inReport() {
                var tiles = Array.prototype.filter.call(
                    grid.querySelectorAll('[data-image-tile][data-preparation-card]'),
                    function (tile) { return tile.getAttribute('data-preparation-in-report') === 'true'; });
                if (!story) { return tiles; }
                return tiles
                    .map(function (tile, index) { return { tile: tile, index: index }; })
                    .sort(function (a, b) {
                        return (isFixed(b.tile) - isFixed(a.tile))
                            || (orderOf(a.tile) - orderOf(b.tile))
                            || (a.index - b.index);
                    })
                    .map(function (entry) { return entry.tile; });
            }
            // Puts a movable tile at a place among the images in the report,
            // never above the fixed ones. In a grid the tile moves; in a story
            // the sequence the places are then numbered in is returned.
            function place(tile, at) {
                var tiles = inReport();
                var fixed = tiles.filter(isFixed);
                var movable = tiles.filter(function (other) { return !isFixed(other) && other !== tile; });
                var index = Math.min(Math.max(at - fixed.length - 1, 0), movable.length);
                if (story) {
                    movable.splice(index, 0, tile);
                    return fixed.concat(movable);
                }
                if (index < movable.length) {
                    grid.insertBefore(tile, movable[index]);
                } else if (movable.length) {
                    movable[movable.length - 1].after(tile);
                } else if (fixed.length) {
                    fixed[fixed.length - 1].after(tile);
                }
                return null;
            }
            function renumber(sequence) {
                renumbering = true;
                (sequence || inReport()).forEach(function (tile, index) {
                    var order = tile.querySelector('[data-preparation-order]');
                    if (order && order.value !== String(index + 1)) {
                        order.value = String(index + 1);
                        order.dispatchEvent(new Event('change', { bubbles: true }));
                    }
                });
                renumbering = false;
            }
            // The place a dragged tile takes when dropped on another: above it.
            function placeAbove(tile, over) {
                var others = inReport().filter(function (other) { return other !== tile; });
                return others.indexOf(over) + 1;
            }

            grid.addEventListener('dragstart', function (event) {
                var grip = event.target.closest('.grip');
                dragging = grip ? tileOf(grip) : null;
                if (!dragging) { return; }
                dragging.classList.add('is-dragging');
                event.dataTransfer.effectAllowed = 'move';
                event.dataTransfer.setData('text/plain', dragging.getAttribute('data-preparation-occurrence') || '');
            });
            grid.addEventListener('dragover', function (event) {
                var over = tileOf(event.target);
                if (!dragging || !over || over === dragging) { return; }
                event.preventDefault();
                over.classList.add('is-drop');
            });
            grid.addEventListener('dragleave', function (event) {
                var over = tileOf(event.target);
                if (over) { over.classList.remove('is-drop'); }
            });
            grid.addEventListener('drop', function (event) {
                var over = tileOf(event.target);
                if (!dragging || !over || over === dragging) { return; }
                event.preventDefault();
                over.classList.remove('is-drop');
                var sequence = null;
                if (isFixed(over)) {
                    sequence = place(dragging, 1);
                } else if (story) {
                    sequence = place(dragging, placeAbove(dragging, over));
                } else {
                    grid.insertBefore(dragging, over);
                }
                renumber(sequence);
            });
            grid.addEventListener('dragend', function () {
                if (dragging) { dragging.classList.remove('is-dragging'); }
                dragging = null;
                grid.querySelectorAll('.is-drop').forEach(function (tile) { tile.classList.remove('is-drop'); });
            });

            // A typed order moves the tile to that place, and every image in
            // the report is numbered again in the order the tiles then stand.
            grid.addEventListener('change', function (event) {
                var order = event.target.closest('[data-preparation-order]');
                var tile = tileOf(order);
                if (renumbering || !order || !tile || order.readOnly || order.value === '') { return; }
                renumber(place(tile, Math.floor(Number(order.value)) || 1));
            });
        });
    }

    bind(document);
    (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bind);
})();



// --- report: the wording blocks (v28 P30) ------------------------------------
// Every block posts through the record's one Save form. The tools here only
// move a row, put the composed sentence back, or add a paragraph, each by
// writing a control the form already carries.
(function () {
    'use strict';

    function bind(root) {
        root.querySelectorAll('[data-report-wording]').forEach(function (panel) {
            if (panel.dataset.wordingBound === 'true') {
                return;
            }
            panel.dataset.wordingBound = 'true';
            // The settings (v45): each item's tick shows or hides its block,
            // the statement's tick its two court declarations. FAO The Court
            // has no block.
            function shownBy(key) {
                return key === 'statement'
                    ? panel.querySelector('[data-sot-court]')
                    : panel.querySelector('[data-wording-block="' + key + '"]');
            }
            document.addEventListener('pegasus:carried-forward', function (event) {
                if (!panel.isConnected || !event.target || !event.target.matches
                    || !event.target.matches('[data-pav-commentary-state]')) {
                    return;
                }
                var raw = String(event.target.value || '').replace(/\r\n/g, '\n');
                var cut = raw.indexOf('\n');
                if (cut < 0) { return; }
                var isOn = raw.slice(0, cut) === '1';
                var nextText = raw.slice(cut + 1);
                var box = panel.querySelector('[data-report-switch="report.valuation_commentary"]');
                var area = panel.querySelector('textarea[name="assessmentFields[report.valuation_commentary_text]"]');
                if (box && box.checked === box.defaultChecked && (!area || area.value === area.defaultValue)) {
                    box.checked = isOn;
                    box.defaultChecked = isOn;
                    var row = shownBy('commentary');
                    if (row) { row.hidden = !box.checked; }
                    if (area) {
                        area.value = nextText;
                        area.defaultValue = nextText;
                    }
                }
            });
            var list = panel.querySelector('[data-wording-list]');
            var template = panel.querySelector('[data-wording-template]');
            var settings = panel.querySelector('[data-wording-settings]');
            if (!list) {
                return;
            }
            var added = 0;

            // What the panel posts, its hidden order and keys included, so a
            // move or a new paragraph is a change too. A commit sends the
            // blocks only while this differs from what was drawn or last
            // landed (#1800); a redrawn panel binds afresh.
            // The report switches and the commentary in the panel are
            // assessment fields, not wording, so they are not counted.
            function state() {
                return JSON.stringify(Array.prototype.filter.call(panel.querySelectorAll('input, textarea, select'), function (control) {
                    return (control.name || '').indexOf('wordingEdits[') === 0;
                }).map(function (control) {
                    return [control.name, control.type === 'checkbox' ? control.checked : control.value];
                }));
            }
            var landed = state();
            // What the Case last refused while its report was not ready, and
            // the refused wording the page has already offered again itself.
            var refused = null;
            var offered = null;
            panel.pegasusWording = {
                state: state,
                changed: function () { var now = state(); return now !== landed && now !== refused; },
                landed: function (sent) { landed = sent; refused = null; },
                refused: function (sent) { refused = sent; },
                // Once for each refused wording: refused again, it waits for
                // the Engineer to change it.
                offerAgain: function () {
                    if (refused === null || refused !== state() || refused === offered) { return false; }
                    offered = refused;
                    refused = null;
                    return true;
                }
            };

            function rows() {
                return Array.prototype.slice.call(list.querySelectorAll('[data-wording-row]'));
            }
            // The order a block carries is its place in the list, so the print
            // order and the window order cannot disagree.
            function renumber() {
                rows().forEach(function (row, at) {
                    var order = row.querySelector('[data-wording-order]');
                    if (order && order.value !== String(at)) {
                        order.value = String(at);
                        order.dispatchEvent(new Event('change', { bubbles: true }));
                    }
                });
            }
            function move(row, delta) {
                var all = rows(), at = all.indexOf(row), swap = all[at + delta];
                if (!swap) { return; }
                if (delta < 0) { list.insertBefore(row, swap); } else { list.insertBefore(swap, row); }
                renumber();
            }

            panel.addEventListener('click', function (event) {
                var row = event.target.closest('[data-wording-row]');
                if (row && event.target.closest('[data-wording-up]')) {
                    event.preventDefault(); move(row, -1); return;
                }
                if (row && event.target.closest('[data-wording-down]')) {
                    event.preventDefault(); move(row, 1); return;
                }
                if (row && event.target.closest('[data-wording-recompose]')) {
                    event.preventDefault();
                    var text = row.querySelector('[data-wording-text]');
                    if (text) {
                        text.value = row.getAttribute('data-wording-composed') || '';
                        text.dispatchEvent(new Event('input', { bubbles: true }));
                    }
                    return;
                }
                if (!event.target.closest('[data-wording-new]') || !template) { return; }
                event.preventDefault();
                added += 1;
                var slot = rows().length;
                var key = 'manual:' + Date.now().toString(36) + '-' + added;
                var holder = document.createElement('div');
                holder.innerHTML = template.innerHTML.split('__i__').join(String(slot)).split('__key__').join(key);
                var fresh = holder.querySelector('[data-wording-row]');
                if (!fresh) { return; }
                list.appendChild(fresh);
                renumber();
                addTick(fresh, slot, key);
                var title = fresh.querySelector('.wbt');
                if (title) { title.focus(); title.select(); }
            });

            panel.addEventListener('change', function (event) {
                var box = event.target.closest('input[type="checkbox"][data-wording-toggle]');
                var shown = box ? shownBy(box.getAttribute('data-wording-toggle')) : null;
                if (shown) { shown.hidden = !box.checked; }
            });
            // A paragraph the Engineer adds gets its tick before the three
            // report switches, posting its own on/off under its slot.
            function addTick(row, slot, key) {
                var before = settings && settings.querySelector('[data-wording-toggle="guide"]');
                if (!before) { return; }
                var name = 'wordingEdits[' + slot + '].Included';
                var tick = document.createElement('label');
                tick.className = 'choice';
                var box = document.createElement('input');
                box.type = 'checkbox'; box.name = name; box.value = 'true'; box.checked = true;
                box.setAttribute('form', 'case-edit-form');
                box.setAttribute('data-wording-included', '');
                box.setAttribute('data-wording-toggle', key);
                var off = document.createElement('input');
                off.type = 'hidden'; off.name = name; off.value = 'false';
                off.setAttribute('form', 'case-edit-form');
                var text = document.createElement('span');
                text.textContent = (row.querySelector('.wbt') || {}).value || '';
                tick.appendChild(box); tick.appendChild(off); tick.appendChild(text);
                settings.insertBefore(tick, before.closest('label') || before);
            }
            // A block's tick reads its heading as the Engineer renames it.
            panel.addEventListener('input', function (event) {
                var title = event.target.closest('input.wbt');
                var row = title ? title.closest('[data-wording-row]') : null;
                var tick = row && settings
                    ? settings.querySelector('[data-wording-toggle="' + row.getAttribute('data-wording-block') + '"]')
                    : null;
                var text = tick && tick.closest('label') ? tick.closest('label').querySelector('span') : null;
                if (text) { text.textContent = title.value; }
            });
        });
    }

    bind(document);
    (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bind);
})();

// --- report: the Report and Fee tabs (v28 P24) -------------------------------
// Two panes of one section. The server renders both, so a browser without
// script reads the fee note under the report; this shows the tabs and keeps
// one pane at a time.
(function () {
    'use strict';

    // The tab the operator is on. A save redraws the section, and the
    // section drawn again opens on the same tab: a fee typed on Fee is not
    // answered by the Report pane.
    var shown = 'report';

    function bind(root) {
        root.querySelectorAll('[data-report-tabs]').forEach(function (tabs) {
            if (tabs.dataset.reportTabsBound === 'true') {
                return;
            }
            tabs.dataset.reportTabsBound = 'true';
            var section = tabs.closest('[data-report]') || document;
            var panes = Array.prototype.slice.call(section.querySelectorAll('[data-report-pane]'));
            var buttons = Array.prototype.slice.call(tabs.querySelectorAll('[data-report-tab]'));
            if (!panes.length || !buttons.length) {
                return;
            }
            tabs.hidden = false;
            function show(name) {
                shown = name;
                panes.forEach(function (pane) {
                    pane.hidden = pane.getAttribute('data-report-pane') !== name;
                });
                buttons.forEach(function (button) {
                    var on = button.getAttribute('data-report-tab') === name;
                    button.setAttribute('aria-selected', on ? 'true' : 'false');
                    button.setAttribute('tabindex', on ? '0' : '-1');
                });
            }
            tabs.addEventListener('click', function (event) {
                var button = event.target.closest('[data-report-tab]');
                if (button) { show(button.getAttribute('data-report-tab')); }
            });
            tabs.addEventListener('keydown', function (event) {
                var at = buttons.indexOf(document.activeElement);
                if (at < 0 || (event.key !== 'ArrowLeft' && event.key !== 'ArrowRight')) { return; }
                event.preventDefault();
                var to = buttons[(at + (event.key === 'ArrowRight' ? 1 : buttons.length - 1)) % buttons.length];
                show(to.getAttribute('data-report-tab'));
                to.focus();
            });
            show(panes.some(function (pane) { return pane.getAttribute('data-report-pane') === shown; }) ? shown : 'report');
        });
    }

    bind(document);
    (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bind);
})();


// --- settlement: the Decisions strip -----------------------------------------
// The outcome and roadworthiness selects show and hide the rows that only
// apply to them. Every control is a plain form field of #case-edit-form, so
// without script the rows the server rendered stand and the operator picks
// the value.
(function () {
    'use strict';

    function control(row) {
        return row ? row.querySelector('select.fi, input.fi, textarea.fi') : null;
    }

    // P29: the codes as a radio group. The select stays the posted control —
    // the show-and-hide rules read it — so the group drives it and the select
    // is hidden only once this runs.
    function bindRadios(section) {
        section.querySelectorAll('[data-decision-radios]').forEach(function (group) {
            var row = group.closest('.dec');
            var select = control(row);
            if (!select) {
                return;
            }
            group.hidden = false;
            select.classList.add('is-driven');
            var buttons = Array.prototype.slice.call(group.querySelectorAll('[data-radio-value]'));
            function paint() {
                var at = 0;
                buttons.forEach(function (button, index) {
                    var on = button.getAttribute('data-radio-value') === select.value;
                    button.setAttribute('aria-checked', on ? 'true' : 'false');
                    if (on) { at = index; }
                });
                buttons.forEach(function (button, index) {
                    button.setAttribute('tabindex', index === at ? '0' : '-1');
                });
            }
            function choose(button, focus) {
                var choice = button.getAttribute('data-radio-value');
                select.value = choice;
                select.dispatchEvent(new Event('input', { bubbles: true }));
                select.dispatchEvent(new Event('change', { bubbles: true }));
                paint();
                if (focus) { button.focus(); }
            }
            group.addEventListener('click', function (event) {
                var button = event.target.closest('[data-radio-value]');
                if (button) { choose(button, false); }
            });
            group.addEventListener('keydown', function (event) {
                var at = buttons.indexOf(document.activeElement);
                if (at < 0) { return; }
                var to = null;
                if (event.key === 'ArrowRight' || event.key === 'ArrowDown') { to = (at + 1) % buttons.length; }
                else if (event.key === 'ArrowLeft' || event.key === 'ArrowUp') { to = (at - 1 + buttons.length) % buttons.length; }
                else if (event.key === 'Home') { to = 0; }
                else if (event.key === 'End') { to = buttons.length - 1; }
                else if (event.key === ' ' || event.key === 'Enter') { event.preventDefault(); choose(buttons[at], true); return; }
                if (to === null) { return; }
                event.preventDefault();
                choose(buttons[to], true);
            });
            select.addEventListener('change', paint);
            paint();
        });
    }

    // P14: the salvage value as a share of the Engineer's Value. The money
    // field stays the posted control; the slider and the snaps write into it.
    function bindSalvageShare(section) {
        var share = section.querySelector('[data-salvage-share]');
        var row = share ? share.closest('.dec') : null;
        var field = row ? row.querySelector('input.fi') : null;
        var range = share ? share.querySelector('[data-salvage-range]') : null;
        if (!share || !field || !range) {
            return;
        }
        var valueControl = section.querySelector('[data-decision-engineer-value]');
        var read = share.querySelector('[data-salvage-read]');
        var snaps = Array.prototype.slice.call(share.querySelectorAll('[data-salvage-snap]'));
        function value() {
            return valueControl ? parseFloat(valueControl.getAttribute('data-engineer-value')) || 0 : 0;
        }
        function money(amount) {
            return '£' + amount.toLocaleString('en-GB', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
        }
        function paint(percent) {
            if (read) { read.textContent = '= ' + (Math.round(percent * 10) / 10) + '% of ' + money(value()); }
            snaps.forEach(function (snap) {
                snap.classList.toggle('on', Math.abs(percent - parseFloat(snap.getAttribute('data-salvage-snap'))) < 0.5);
            });
        }
        function fromField() {
            var amount = parseFloat(field.value) || 0;
            var current = value();
            var percent = current > 0 ? amount / current * 100 : 0;
            range.value = String(Math.max(0, Math.min(100, Math.round(percent))));
            paint(percent);
        }
        function fromRange() {
            var percent = parseFloat(range.value) || 0;
            field.value = (value() * percent / 100).toFixed(2);
            field.dispatchEvent(new Event('input', { bubbles: true }));
            paint(percent);
        }
        range.addEventListener('input', fromRange);
        field.addEventListener('input', fromField);
        if (valueControl) {
            valueControl.addEventListener('input', fromField);
            valueControl.addEventListener('change', fromField);
            if (typeof MutationObserver === 'function') {
                new MutationObserver(fromField).observe(valueControl, {
                    attributes: true, childList: true, characterData: true, subtree: true
                });
            }
        }
        share.addEventListener('click', function (event) {
            var snap = event.target.closest('[data-salvage-snap]');
            if (!snap) { return; }
            range.value = snap.getAttribute('data-salvage-snap');
            fromRange();
        });
        fromField();
    }

    // P15: a bank wording joins the typed reason.
    function bindReasonBank(section) {
        var bank = section.querySelector('[data-reason-bank]');
        var row = section.querySelector('[data-decision="assessment.unroadworthy_reason"]');
        var area = row ? row.querySelector('textarea.fi') : null;
        if (!bank || !area) {
            return;
        }
        bank.addEventListener('click', function (event) {
            var pick = event.target.closest('[data-bank-wording]');
            if (pick) {
                var wording = pick.getAttribute('data-bank-wording');
                var text = (area.value || '').trim();
                if (text.toLowerCase().indexOf(wording.toLowerCase()) < 0) {
                    // The reason finishes the sentence the row opens, so a
                    // wording keeps its small first letter.
                    area.value = text.length === 0
                        ? wording
                        : text.replace(/\.$/, '') + ' and ' + wording;
                    area.dispatchEvent(new Event('input', { bubbles: true }));
                }
                return;
            }
        });
    }

    function bind(root) {
        root.querySelectorAll('[data-settlement]').forEach(function (section) {
            if (section.dataset.settlementBound === 'true') {
                return;
            }
            section.dataset.settlementBound = 'true';

            var outcome = control(section.querySelector('[data-decision="assessment.outcome"]'));
            var legal = control(section.querySelector('[data-decision="assessment.legal_status"]'));
            // The Decisions choices are selects; the v28 P29 radio group is gone (v36 item J).
            bindSalvageShare(section);
            bindReasonBank(section);

            function show(when, on) {
                section.querySelectorAll('[data-shown-when="' + when + '"]').forEach(function (element) {
                    element.hidden = !on;
                });
                // P29: the line that says the salvage rows do not apply is the
                // other half of the same rule.
                section.querySelectorAll('[data-hidden-when="' + when + '"]').forEach(function (element) {
                    element.hidden = on;
                });
            }
            function sync() {
                if (outcome) {
                    show('total-loss', outcome.value === 'total_loss');
                }
                if (legal) {
                    show('unroadworthy', legal.value === 'unroadworthy');
                }
            }
            if (outcome) { outcome.addEventListener('change', sync); }
            if (legal) { legal.addEventListener('change', sync); }
            sync();
        });
    }
    bind(document);
    (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bind);
})();

// --- saved document previews -------------------------------------------------
// Fetch once, then give the viewer and its Download action the same Blob URL.
// A Files row's preview is a rendering of the document the row names, so its
// Download stays the row's own file. Plain links remain the no-script path.
(function () {
    'use strict';

    function currentViewer() {
        var viewer = window.pegasusCaseViewer;
        return viewer && typeof viewer.openDocument === 'function' ? viewer : null;
    }

    async function openInViewer(trigger, viewer) {
        var menu = trigger.closest('details[data-menu]');
        if (menu) { menu.open = false; }
        // A preview renders on demand. The press shows on the link, or on its
        // menu's button once the menu has closed, until the document opens.
        var shown = menu ? menu.querySelector('summary') : trigger;
        if (shown && shown.hasAttribute('data-busy')) { return; }
        if (window.pegasusBusy) { window.pegasusBusy.start(shown, null, trigger.getAttribute('data-busy-label')); }
        try {
            var preview = await window.pegasusUi.fetchPreview(trigger.href);
            var original = trigger.getAttribute('data-download-href');
            var named = trigger.getAttribute('data-file-name');
            viewer.openDocument({
                href: preview.url,
                name: (original ? named || preview.name : preview.name || named) || 'Estimate PDF',
                download: original || preview.url,
                downloadLabel: trigger.hasAttribute('data-report-preview') ? 'Download draft' : 'Download',
                revoke: preview.url,
                invoker: trigger
            });
        } catch (error) {
            if (typeof window.pegasusToast === 'function') { window.pegasusToast(error.message); }
            else { window.alert(error.message); }
        } finally {
            if (window.pegasusBusy) { window.pegasusBusy.end(shown); }
        }
    }

    function bind(root) {
        root.querySelectorAll('[data-document-preview]').forEach(function (trigger) {
            if (trigger.dataset.documentPreviewBound === 'true') { return; }
            trigger.dataset.documentPreviewBound = 'true';
            trigger.addEventListener('click', function (event) {
                var viewer = currentViewer();
                if (!viewer) { return; }
                event.preventDefault();
                openInViewer(trigger, viewer);
            });
        });
    }
    bind(document);
    (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bind);

    // The report Generate report has just stored opens by itself, once: the
    // page that follows the generation carries the mark on its Open report
    // link, whether it was swapped in or loaded whole. The mark is taken off
    // as it is read, so a section kept across a later swap cannot open the
    // report again, and no later page carries it.
    function openOnArrival() {
        var trigger = document.querySelector('[data-document-preview][data-open-on-arrival="true"]');
        if (!trigger) { return; }
        trigger.removeAttribute('data-open-on-arrival');
        var viewer = currentViewer();
        if (viewer) { openInViewer(trigger, viewer); }
    }
    document.addEventListener('pegasus:case-swapped', openOnArrival);
    // The viewer is bound further down this file, so a whole page is read
    // once every block has run.
    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', openOnArrival);
    } else {
        window.setTimeout(openOnArrival, 0);
    }
})();


// --- files -----------------------------------------------------------------
// --- files: tabs, the Correspondence message dialog, image preparation staging,
//     tiles, the viewer and crop ------------------------------------------------
// v26 § Files, § Image viewer, § Crop and tag. The crop is a stored rectangle
// over the rotated source (Core's CaseAssetCrop), staged into the one Case
// form as preparationEdits[i].* and posted by Save; nothing here writes a
// file or a mutation of its own. Every binder is root-scoped and idempotent.
(function () {
    'use strict';

    // ---- helpers -------------------------------------------------------------
    function number(value, fallback) {
        var parsed = Number(value);
        return Number.isFinite(parsed) ? parsed : fallback;
    }
    function clamp(value, low, high) { return Math.max(low, Math.min(high, value)); }
    function round7(value) { return Math.round(value * 10000000) / 10000000; }
    function all(root, selector) { return Array.prototype.slice.call((root || document).querySelectorAll(selector)); }
    function normalRotation(value) { return ((Math.round(value / 90) * 90) % 360 + 360) % 360; }
    function isFull(c) { return c.left === 0 && c.top === 0 && c.width === 1 && c.height === 1; }
    function sameCrop(a, b) {
        return Math.abs(a.left - b.left) < .0000001 && Math.abs(a.top - b.top) < .0000001
            && Math.abs(a.width - b.width) < .0000001 && Math.abs(a.height - b.height) < .0000001;
    }
    // A rectangle in the rotated source's fractions, re-expressed after a
    // further quarter turn clockwise (so a selection follows the image while
    // the operator rotates in the crop editor).
    function turnRect(r, degrees) {
        var d = normalRotation(degrees);
        if (d === 90) { return { left: 1 - (r.top + r.height), top: r.left, width: r.height, height: r.width }; }
        if (d === 180) { return { left: 1 - r.left - r.width, top: 1 - r.top - r.height, width: r.width, height: r.height }; }
        if (d === 270) { return { left: r.top, top: 1 - (r.left + r.width), width: r.height, height: r.width }; }
        return { left: r.left, top: r.top, width: r.width, height: r.height };
    }
    // The stored crop is over the rotated source; the <img> element's own
    // coordinate space is the unrotated one, which clip-path and translate use.
    function unrotate(c, rotation) { return turnRect(c, 360 - normalRotation(rotation)); }
    function cropLabel(c) {
        return isFull(c)
            ? 'Full frame'
            : 'Left ' + fmt(c.left) + ' · Top ' + fmt(c.top) + ' · Width ' + fmt(c.width) + ' · Height ' + fmt(c.height);
        function fmt(v) { return String(Math.round(v * 100) / 100); }
    }
    function rotationLabel(r) { return r ? r + '°' : 'None'; }

    // Lays an <img> out so the crop region (in the rotated source's
    // fractions) fills the box; the image is expected to sit centred at its
    // natural aspect (max-width/max-height 100%). Returns nothing; writes the
    // element's transform and clip-path.
    function fitImage(img, crop, rotation, boxWidth, boxHeight, zoom) {
        var rot = normalRotation(rotation);
        var rotated = rot % 180 !== 0;
        var W = img.clientWidth, H = img.clientHeight;
        img.style.clipPath = '';
        if (!W || !H) {
            img.style.transform = 'rotate(' + rot + 'deg)';
            return;
        }
        var bw = rotated ? boxHeight : boxWidth;
        var bh = rotated ? boxWidth : boxHeight;
        var c = unrotate(crop || { left: 0, top: 0, width: 1, height: 1 }, rot);
        var k = Math.min(bw / (c.width * W), bh / (c.height * H));
        if (!Number.isFinite(k) || k <= 0) { k = 1; }
        var tx = -k * (c.left + c.width / 2 - .5) * W;
        var ty = -k * (c.top + c.height / 2 - .5) * H;
        if (!isFull(c)) {
            img.style.clipPath = 'inset(' + (c.top * 100) + '% ' + ((1 - c.left - c.width) * 100) + '% ' + ((1 - c.top - c.height) * 100) + '% ' + (c.left * 100) + '%)';
        }
        img.style.transform = 'rotate(' + rot + 'deg) ' + (zoom ? 'scale(2)' : 'translate(' + tx.toFixed(1) + 'px,' + ty.toFixed(1) + 'px) scale(' + k.toFixed(4) + ')');
    }

    // ---- preparation staging ------------------------------------------------------
    // One state per image occurrence, seeded from the [data-preparation-card]
    // attributes and kept on the Case form element, so an in-place swap (a
    // new form) starts clean from what the server now holds.
    function saveForm() { return document.getElementById('case-edit-form'); }
    function staged() {
        var form = saveForm();
        if (!form) { return null; }
        return form.__pegasusPreparationStaged || (form.__pegasusPreparationStaged = {});
    }
    function cardsFor(id) {
        return all(document, '[data-preparation-card][data-preparation-occurrence="' + id + '"]');
    }
    function seed(card) {
        var store = staged();
        if (!store) { return null; }
        var id = card.getAttribute('data-preparation-occurrence');
        if (!store[id]) {
            var crop = {
                left: number(card.getAttribute('data-preparation-crop-left'), 0),
                top: number(card.getAttribute('data-preparation-crop-top'), 0),
                width: number(card.getAttribute('data-preparation-crop-width'), 1),
                height: number(card.getAttribute('data-preparation-crop-height'), 1)
            };
            store[id] = {
                id: id,
                version: number(card.getAttribute('data-preparation-version'), 0),
                // Whether the report uses the image is the server's, posted at
                // once (operator, 26 September 2026): read here, never staged.
                inReport: card.getAttribute('data-preparation-in-report') === 'true',
                order: card.getAttribute('data-preparation-order') ? number(card.getAttribute('data-preparation-order'), null) : null,
                rotation: normalRotation(number(card.getAttribute('data-preparation-rotation'), 0)),
                fullPage: card.getAttribute('data-preparation-full-page') === 'true',
                crop: crop,
                stored: { rotation: normalRotation(number(card.getAttribute('data-preparation-rotation'), 0)), crop: { left: crop.left, top: crop.top, width: crop.width, height: crop.height } },
                preview: card.getAttribute('data-preparation-preview') || '',
                changed: false
            };
        }
        return store[id];
    }
    function get(id) {
        var store = staged();
        if (!store) { return null; }
        if (store[id]) { return store[id]; }
        var card = cardsFor(id)[0];
        return card ? seed(card) : null;
    }
    function writeHidden() {
        var form = saveForm();
        var store = staged();
        if (!form || !store) { return; }
        all(form, '[data-preparation-hidden]').forEach(function (element) { element.remove(); });
        var index = 0;
        Object.keys(store).forEach(function (id) {
            var value = store[id];
            if (!value.changed) { return; }
            [
                ['OccurrenceId', value.id], ['ExpectedPreparationVersion', value.version],
                ['Order', value.inReport && value.order !== null ? value.order : ''], ['Rotation', value.rotation],
                ['CropLeft', round7(value.crop.left)], ['CropTop', round7(value.crop.top)],
                ['CropWidth', round7(value.crop.width)], ['CropHeight', round7(value.crop.height)],
                ['FullPage', value.fullPage ? 'true' : 'false']
            ].forEach(function (field) {
                var input = document.createElement('input');
                input.type = 'hidden';
                input.name = 'preparationEdits[' + index + '].' + field[0];
                input.value = field[1];
                input.setAttribute('data-preparation-hidden', '');
                form.appendChild(input);
            });
            index += 1;
        });
        // The frame listens for input on the form's controls and commits the
        // staged edits after the idle.
        var marker = form.querySelector('input[name="editLeaseToken"]') || form;
        marker.dispatchEvent(new Event('input', { bubbles: true }));
    }
    function isStagedDifferent(value) {
        return value.rotation !== value.stored.rotation || !sameCrop(value.crop, value.stored.crop);
    }
    // Every tile, strip button and card that shows this occurrence follows the
    // staged state: the thumbnail already shows the saved region; a staged
    // change draws the full image with the new region over it.
    function sync(id) {
        var value = get(id);
        if (!value) { return; }
        cardsFor(id).forEach(function (card) {
            var order = card.querySelector('[data-preparation-order]');
            if (order) { order.value = value.order === null ? '' : value.order; order.disabled = !value.inReport; }
            // v28 P41 and P50: the tile's Full page flag and its order cell
            // are an image in the report's.
            var orderCell = card.querySelector('[data-image-order-cell]');
            if (orderCell) { orderCell.hidden = !value.inReport; }
            var fullButton = card.querySelector('[data-image-full-page]');
            if (fullButton) {
                fullButton.hidden = !value.inReport;
                fullButton.setAttribute('aria-pressed', value.fullPage ? 'true' : 'false');
            }
            var fullChip = card.querySelector('[data-image-full-chip]');
            if (fullChip) { fullChip.hidden = !value.fullPage; }
        });
        all(document, '[data-evidence-preparation-occurrence="' + id + '"]').forEach(function (anchor) {
            var image = anchor.querySelector('img');
            if (image) { paintTile(anchor, image, value); }
            var badge = anchor.querySelector('.rot');
            if (badge) {
                badge.textContent = value.rotation ? value.rotation + '°' : '';
                badge.hidden = !value.rotation;
            }
        });
        if (viewer && viewer.open && viewer.current() && viewer.current().occurrence === id) {
            viewer.render();
        }
    }
    function paintTile(box, image, value) {
        if (!isStagedDifferent(value)) {
            box.classList.remove('is-staged');
            image.style.transform = '';
            image.style.clipPath = '';
            if (image.dataset.plainSrc && image.getAttribute('src') !== image.dataset.plainSrc) {
                image.setAttribute('src', image.dataset.plainSrc);
            }
            return;
        }
        if (!image.dataset.plainSrc) { image.dataset.plainSrc = image.getAttribute('src') || ''; }
        var full = value.preview || box.getAttribute('href') || image.dataset.plainSrc;
        box.classList.add('is-staged');
        var draw = function () { fitImage(image, value.crop, value.rotation, box.clientWidth, box.clientHeight, false); };
        if (image.getAttribute('src') !== full) {
            image.addEventListener('load', draw, { once: true });
            image.setAttribute('src', full);
        } else if (image.complete) {
            draw();
        } else {
            image.addEventListener('load', draw, { once: true });
        }
    }
    function set(id, patch) {
        var value = get(id);
        if (!value) { return null; }
        if (patch.order !== undefined) { value.order = patch.order === null ? null : Math.max(1, Math.floor(number(patch.order, 1))); }
        // An image the report does not use never claims a page of its own.
        if (patch.fullPage !== undefined) { value.fullPage = !!patch.fullPage; }
        if (!value.inReport) { value.fullPage = false; }
        if (patch.rotation !== undefined) { value.rotation = normalRotation(patch.rotation); }
        if (patch.crop !== undefined) {
            value.crop = {
                left: clamp(round7(patch.crop.left), 0, 1), top: clamp(round7(patch.crop.top), 0, 1),
                width: clamp(round7(patch.crop.width), 0, 1), height: clamp(round7(patch.crop.height), 0, 1)
            };
        }
        value.changed = true;
        sync(id);
        writeHidden();
        return value;
    }
    // In report is posted at once through the tile's own form (operator, 26
    // September 2026), so the tile and the viewer press the same button.
    function toggleInReport(id, on) {
        var value = get(id);
        var form = document.querySelector('[data-image-in-report-form="' + id + '"]');
        if (!value || !form || value.inReport === on) { return; }
        form.requestSubmit();
    }
    // A document action (a tag, In report) changed the images on the server
    // while the Case form holds unsaved changes: take the preparation version,
    // the report flag and the place the server now holds, and keep the staged
    // rotation and crop.
    function adopt(id, tile) {
        var store = staged();
        var value = store && store[id];
        if (!value) { return; }
        value.version = number(tile.getAttribute('data-preparation-version'), value.version);
        var inReport = tile.getAttribute('data-preparation-in-report') === 'true';
        if (inReport !== value.inReport) {
            value.inReport = inReport;
            if (!inReport) { value.fullPage = false; }
        }
        // A document action waits for staged edits to commit, so the place
        // the server now holds already counts any order staged here.
        value.order = tile.getAttribute('data-preparation-order') ? number(tile.getAttribute('data-preparation-order'), null) : null;
        if (value.changed) { writeHidden(); }
    }
    window.pegasusCasePreparation = {
        adopt: adopt,
        openCrop: function (id) { if (viewer) { viewer.openCrop(id); } }
    };

    function bindPreparationCards(root) {
        all(root, '[data-preparation-card]').forEach(function (card) {
            if (card.dataset.preparationBound === 'true') { sync(card.getAttribute('data-preparation-occurrence')); return; }
            card.dataset.preparationBound = 'true';
            var value = seed(card);
            if (!value) { return; }
            all(card, '[data-image-report]').forEach(function (enhanced) { enhanced.hidden = false; });
            sync(value.id);
            var order = card.querySelector('[data-preparation-order]');
            if (order) { order.addEventListener('change', function () { set(value.id, { order: order.value === '' ? null : order.value }); }); }
            all(card, '[data-preparation-rotate]').forEach(function (button) {
                button.addEventListener('click', function () {
                    var current = get(value.id);
                    set(value.id, { rotation: current.rotation + number(button.getAttribute('data-preparation-rotate'), 0) });
                });
            });
            // v28 P41: Full page is a flag on an image the report uses.
            var fullPage = card.querySelector('[data-image-full-page]');
            if (fullPage) {
                fullPage.addEventListener('click', function (event) {
                    event.preventDefault();
                    event.stopPropagation();
                    var current = get(value.id);
                    if (!current || !current.inReport) { return; }
                    set(value.id, { fullPage: !current.fullPage });
                });
            }
        });
        all(root, '[data-preparation-crop]').forEach(function (button) {
            if (button.dataset.cropBound === 'true') { return; }
            button.dataset.cropBound = 'true';
            button.addEventListener('click', function () {
                var owner = button.closest('[data-preparation-occurrence]');
                var id = button.getAttribute('data-preparation-crop-occurrence')
                    || (owner ? owner.getAttribute('data-preparation-occurrence') : null);
                if (id) { window.pegasusCasePreparation.openCrop(id); }
            });
        });
        all(root, '[data-tile-view], .th-view').forEach(function (button) {
            if (button.dataset.viewBound === 'true') { return; }
            button.dataset.viewBound = 'true';
            button.addEventListener('click', function (event) {
                event.preventDefault();
                event.stopPropagation();
                var item = button.closest('[data-evidence-item]');
                if (item && viewer) { viewer.open(item); }
            });
        });
        // Tiles for occurrences whose state was seeded elsewhere (the Damage
        // strip, the Report strip) follow the staged state too.
        all(root, '[data-evidence-preparation-occurrence]').forEach(function (anchor) {
            var id = anchor.getAttribute('data-evidence-preparation-occurrence');
            if (id && get(id)) { sync(id); }
        });
    }
    window.addEventListener('resize', function () {
        var store = staged();
        if (!store) { return; }
        Object.keys(store).forEach(function (id) { if (isStagedDifferent(store[id])) { sync(id); } });
    });

    // ---- the viewer -------------------------------------------------------------
    var viewer = null;
    var previewKind = window.pegasusUi.previewKind;
    function buildViewer(host) {
        var image = host.querySelector('[data-viewer-image]');
        var frame = host.querySelector('[data-viewer-document]');
        var video = host.querySelector('[data-viewer-video]');
        var stage = host.querySelector('[data-viewer-stage]');
        var name = host.querySelector('[data-viewer-name]');
        var tag = host.querySelector('[data-viewer-tag]');
        var position = host.querySelector('[data-viewer-position]');
        var viewTools = host.querySelector('[data-viewer-view-tools]');
        var cropTools = host.querySelector('[data-viewer-crop-tools]');
        var rotateButton = host.querySelector('[data-viewer-rotate]');
        var zoomButton = host.querySelector('[data-viewer-zoom]');
        var zoomLabel = host.querySelector('[data-viewer-zoom-label]');
        var cropButton = host.querySelector('[data-viewer-crop]');
        var snapshotButton = host.querySelector('[data-viewer-snapshot]');
        var snapshotForm = host.querySelector('[data-viewer-snapshot-form]');
        var snapshotKeyInput = snapshotForm ? snapshotForm.querySelector('input[name="operationKey"]') : null;
        var snapshotBaseKey = snapshotKeyInput ? snapshotKeyInput.value : '';
        var snapshotSequence = 0;
        var snapshotBusy = false;
        var download = host.querySelector('[data-viewer-download]');
        var downloadLabel = host.querySelector('[data-viewer-download-label]');
        var inReportWrap = host.querySelector('[data-viewer-in-report-wrap]');
        var inReport = host.querySelector('[data-viewer-in-report]');
        var cropStatus = host.querySelector('[data-viewer-crop-status]');
        var aspect = host.querySelector('[data-viewer-aspect]');
        var strip = host.querySelector('[data-viewer-strip]');
        var downloadDefault = downloadLabel ? downloadLabel.textContent : 'Download';
        // Pop out (operator, 9 October 2026): the images window, opened on
        // the image in view. The window has no Pop out of its own.
        var popout = host.querySelector('[data-viewer-popout]');
        var popoutBase = popout ? popout.getAttribute('href') || '' : '';
        var standalone = host.getAttribute('data-viewer-standalone') === 'true';

        var state = { open: false, items: [], index: 0, rotation: 0, zoom: false, invoker: null, crop: null, kind: '' };
        // The crop editor's working copy: rotation and the selection in the
        // rotated source's fractions, or null for the whole frame.
        var crop = { id: null, rotation: 0, selection: null, aspect: 'free', drag: null, layer: null, box: null };

        function current() { return state.items[state.index] || null; }
        function itemFrom(trigger, extra) {
            var id = trigger.getAttribute('data-evidence-preparation-occurrence') || '';
            var img = trigger.querySelector('img');
            return {
                href: trigger.getAttribute('href') || '',
                downloadHref: trigger.getAttribute('data-download-href') || trigger.getAttribute('href') || '',
                mediaType: trigger.getAttribute('data-media-type') || '',
                name: trigger.getAttribute('data-file-name') || '',
                thumb: trigger.getAttribute('data-thumb') || (img ? img.getAttribute('src') : '') || '',
                tag: trigger.getAttribute('data-tag') || '',
                occurrence: id,
                occurrenceId: trigger.getAttribute('data-evidence-occurrence') || '',
                excluded: trigger.classList.contains('off'),
                downloadLabel: extra && extra.downloadLabel ? extra.downloadLabel : downloadDefault,
                element: trigger
            };
        }
        function preparable(item) { return !!(item && item.occurrence && get(item.occurrence)); }

        function focusable() {
            return all(host, 'button, [href], input, select, textarea, [tabindex]:not([tabindex="-1"])').filter(function (element) {
                return !element.disabled && !element.hidden && element.getClientRects().length > 0 && !element.closest('[hidden]');
            });
        }
        function stageBox() {
            return { width: stage.clientWidth - 28, height: stage.clientHeight - 28 };
        }
        function fit() {
            var item = current();
            if (!item || state.kind !== 'image') { return; }
            var box = stageBox();
            var rotated = state.rotation % 180 !== 0;
            image.style.maxWidth = (rotated ? stage.clientHeight : stage.clientWidth) - 28 + 'px';
            image.style.maxHeight = (rotated ? stage.clientWidth : stage.clientHeight) - 28 + 'px';
            if (state.crop) {
                image.style.clipPath = '';
                image.style.transform = 'rotate(' + state.rotation + 'deg)';
                placeLayer();
                return;
            }
            var value = preparable(item) ? get(item.occurrence) : null;
            fitImage(image, value ? value.crop : null, state.rotation, box.width, box.height, state.zoom);
        }
        function render() {
            var item = current();
            if (!item) { return; }
            var kind = item.kind || previewKind(item.mediaType);
            state.kind = kind;
            name.textContent = item.name;
            var value = preparable(item) ? get(item.occurrence) : null;
            tag.textContent = item.tag || '';
            tag.hidden = !item.tag;
            position.textContent = state.items.length > 1 ? (state.index + 1) + ' of ' + state.items.length : '';
            image.hidden = kind !== 'image';
            frame.hidden = kind !== 'document';
            video.hidden = kind !== 'video';
            stage.classList.toggle('is-zoomed', state.zoom && kind === 'image' && !state.crop);
            stage.classList.toggle('is-cropping', !!state.crop);
            stage.setAttribute('aria-busy', 'true');
            if (kind === 'image') {
                frame.removeAttribute('src'); video.removeAttribute('src');
                image.alt = item.name;
                if (image.getAttribute('src') !== item.href) {
                    image.addEventListener('load', function () { stage.removeAttribute('aria-busy'); fit(); }, { once: true });
                    image.setAttribute('src', item.href);
                } else { stage.removeAttribute('aria-busy'); }
                image.style.clipPath = '';
                image.style.transform = '';
                fit();
                window.requestAnimationFrame(fit);
            } else if (kind === 'document') {
                image.removeAttribute('src'); video.removeAttribute('src');
                frame.title = item.name;
                frame.addEventListener('load', function () { stage.removeAttribute('aria-busy'); }, { once: true });
                frame.src = item.href;
            } else if (kind === 'video') {
                image.removeAttribute('src'); frame.removeAttribute('src');
                video.addEventListener('loadedmetadata', function () { stage.removeAttribute('aria-busy'); }, { once: true });
                video.src = item.href;
                video.load();
            } else {
                stage.removeAttribute('aria-busy');
            }
            download.href = item.downloadHref;
            download.setAttribute('download', item.name);
            if (downloadLabel) { downloadLabel.textContent = item.downloadLabel || downloadDefault; }
            rotateButton.hidden = kind !== 'image';
            zoomButton.hidden = kind !== 'image';
            if (zoomLabel) { zoomLabel.textContent = state.zoom ? 'Fit' : 'Zoom'; }
            cropButton.hidden = kind !== 'image' || !value;
            if (snapshotButton) {
                snapshotButton.hidden = kind !== 'video' || !item.occurrenceId || !snapshotForm;
                syncSnapshotButton();
            }
            if (popout) {
                popout.hidden = kind !== 'image' || !item.occurrenceId;
                if (item.occurrenceId) { popout.setAttribute('href', popoutBase + '?image=' + encodeURIComponent(item.occurrenceId)); }
            }
            inReportWrap.hidden = kind !== 'image' || !value;
            if (value) { inReport.checked = value.inReport; }
            viewTools.hidden = !!state.crop;
            cropTools.hidden = !state.crop;
            host.querySelector('[data-viewer-prev]').disabled = state.items.length < 2;
            host.querySelector('[data-viewer-next]').disabled = state.items.length < 2;
            renderStrip();
            if (state.crop) { renderCropTools(); }
        }
        function renderStrip() {
            strip.innerHTML = '';
            if (state.items.length < 2) { strip.hidden = true; return; }
            strip.hidden = false;
            state.items.forEach(function (item, at) {
                var button = document.createElement('button');
                button.type = 'button';
                var value = preparable(item) ? get(item.occurrence) : null;
                var excluded = value ? !value.inReport : item.excluded;
                button.className = (at === state.index ? 'on' : '') + (excluded ? ' off' : '');
                button.setAttribute('aria-label', item.name);
                button.title = item.name;
                var kind = item.kind || previewKind(item.mediaType);
                if (kind === 'image' && item.thumb) {
                    var thumb = document.createElement('img');
                    thumb.src = item.thumb;
                    thumb.alt = '';
                    button.appendChild(thumb);
                } else {
                    button.classList.add('doc');
                    button.textContent = item.name;
                }
                button.addEventListener('click', function () { go(at); });
                strip.appendChild(button);
            });
            var on = strip.querySelector('.on');
            if (on) { strip.scrollLeft = Math.max(0, on.offsetLeft - strip.clientWidth / 2 + 42); }
        }
        function go(at) {
            if (state.crop) { cancelCrop(); }
            state.index = (at + state.items.length) % state.items.length;
            state.zoom = false;
            var item = current();
            var value = item && preparable(item) ? get(item.occurrence) : null;
            state.rotation = value ? value.rotation : 0;
            render();
        }
        function step(offset) { if (state.items.length > 1) { go(state.index + offset); } }

        function open(trigger, extra) {
            var set = trigger.closest('[data-evidence-set]');
            state.items = (set ? all(set, '[data-evidence-item]') : [trigger])
                .filter(function (candidate) { return previewKind(candidate.getAttribute('data-media-type')) !== ''; })
                .map(function (candidate) { return itemFrom(candidate, extra); });
            var start = state.items.findIndex(function (item) { return item.element === trigger; });
            state.invoker = trigger;
            show(start < 0 ? 0 : start);
        }
        function openDocument(options) {
            state.items.forEach(function (item) { if (item.revoke) { URL.revokeObjectURL(item.revoke); } });
            state.items = [{
                href: options.href, downloadHref: options.download || options.href, mediaType: 'application/pdf', kind: 'document',
                name: options.name || '', thumb: '', tag: '', occurrence: '', excluded: false,
                downloadLabel: options.downloadLabel || downloadDefault, element: null, revoke: options.revoke || ''
            }];
            state.invoker = options.invoker || document.activeElement;
            show(0);
        }
        function show(at) {
            state.open = true;
            state.crop = null;
            host.hidden = false;
            document.body.classList.add('has-viewer');
            document.addEventListener('keydown', onKeydown, true);
            go(at);
            try { host.focus({ preventScroll: true }); } catch (_) { host.focus(); }
            bringIntoView();
        }
        // Every way in (a tile, a preview, a card's crop) shows the viewer
        // through show(), so this is the one place that brings it into view
        // when the operator opened it from further up the Case.
        function bringIntoView() {
            var box = host.getBoundingClientRect();
            if (box.top >= 0 && box.bottom <= window.innerHeight) { return; }
            var reduced = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
            host.scrollIntoView({ block: 'start', behavior: reduced ? 'auto' : 'smooth' });
        }
        function close() {
            if (state.crop) { cancelCrop(); }
            state.open = false;
            host.hidden = true;
            document.body.classList.remove('has-viewer');
            document.removeEventListener('keydown', onKeydown, true);
            image.removeAttribute('src'); frame.removeAttribute('src'); video.removeAttribute('src'); video.load();
            state.items.forEach(function (item) { if (item.revoke) { URL.revokeObjectURL(item.revoke); item.revoke = ''; } });
            image.style.transform = ''; image.style.clipPath = '';
            stage.removeAttribute('aria-busy');
            if (state.invoker && typeof state.invoker.focus === 'function') { state.invoker.focus(); }
        }
        function rotate() {
            if (state.kind !== 'image' || state.crop) { return; }
            state.rotation = normalRotation(state.rotation + 90);
            render();
        }
        function zoom() {
            if (state.kind !== 'image' || state.crop) { return; }
            state.zoom = !state.zoom;
            render();
        }
        function syncSnapshotButton() {
            if (!snapshotButton || snapshotBusy) { return; }
            snapshotButton.disabled = state.kind !== 'video'
                || video.readyState < 2
                || !video.videoWidth
                || !video.videoHeight;
        }
        function snapshotFailureMessage() {
            return (snapshotButton && snapshotButton.getAttribute('data-snapshot-error'))
                || 'The video snapshot could not be saved.';
        }
        function snapshotVideo() {
            var item = current();
            if (!snapshotButton || !snapshotForm || snapshotBusy || state.kind !== 'video'
                || !item || !item.occurrenceId || video.readyState < 2 || !video.videoWidth || !video.videoHeight) {
                return;
            }
            video.pause();
            var timestampMs = Math.max(0, Math.round((video.currentTime || 0) * 1000));
            var sourceWidth = video.videoWidth;
            var sourceHeight = video.videoHeight;
            var maxDimension = 4096;
            var scale = Math.min(1, maxDimension / Math.max(sourceWidth, sourceHeight));
            var canvas = document.createElement('canvas');
            canvas.width = Math.max(1, Math.round(sourceWidth * scale));
            canvas.height = Math.max(1, Math.round(sourceHeight * scale));
            var context2d = canvas.getContext('2d');
            if (!context2d) {
                if (typeof window.pegasusToast === 'function') { window.pegasusToast(snapshotFailureMessage(), 'danger'); }
                return;
            }
            try {
                context2d.drawImage(video, 0, 0, canvas.width, canvas.height);
            } catch (_) {
                if (typeof window.pegasusToast === 'function') { window.pegasusToast(snapshotFailureMessage(), 'danger'); }
                return;
            }
            snapshotBusy = true;
            if (window.pegasusBusy) { window.pegasusBusy.start(snapshotButton); }
            snapshotButton.disabled = true;
            canvas.toBlob(function (blob) {
                if (!blob) {
                    snapshotBusy = false;
                    if (window.pegasusBusy) { window.pegasusBusy.end(snapshotButton); }
                    syncSnapshotButton();
                    if (typeof window.pegasusToast === 'function') { window.pegasusToast(snapshotFailureMessage(), 'danger'); }
                    return;
                }
                snapshotSequence += 1;
                var body = new FormData(snapshotForm);
                body.set('videoOccurrenceId', item.occurrenceId);
                body.set('timestampMs', String(timestampMs));
                body.set('operationKey', snapshotBaseKey + '-' + snapshotSequence);
                var leaseInput = document.querySelector('#case-edit-form [name="editLeaseToken"]');
                if (leaseInput && leaseInput.value) { body.set('editLeaseToken', leaseInput.value); }
                body.set('snapshot', blob, 'snapshot.jpg');
                var done = false;
                var serverAnnounced = false;
                var action = snapshotForm.getAttribute('action') || window.location.href;
                fetch(action, {
                    method: 'POST', body: body, credentials: 'same-origin', redirect: 'follow',
                    headers: { 'X-Requested-With': 'fetch', 'Accept': 'text/html' }
                }).then(function (response) {
                    if (!response.ok) { throw new Error(snapshotFailureMessage()); }
                    return response.text();
                }).then(function (html) {
                    if (typeof window.pegasusCaseWorkspaceApplySnapshot !== 'function') {
                        throw new Error(snapshotFailureMessage());
                    }
                    serverAnnounced = true;
                    done = window.pegasusCaseWorkspaceApplySnapshot(html);
                    if (item.occurrenceId && (!state.invoker || !state.invoker.isConnected)) {
                        var refreshed = document.querySelector('#section-files [data-evidence-item][data-evidence-occurrence="' + item.occurrenceId + '"]');
                        if (refreshed) { state.invoker = refreshed; item.element = refreshed; }
                    }
                }).catch(function () {
                    done = false;
                    if (!serverAnnounced && typeof window.pegasusToast === 'function') {
                        window.pegasusToast(snapshotFailureMessage(), 'danger');
                    }
                }).finally(function () {
                    snapshotBusy = false;
                    if (window.pegasusBusy) { window.pegasusBusy.end(snapshotButton, done ? { done: true } : undefined); }
                    syncSnapshotButton();
                });
            }, 'image/jpeg', 0.92);
        }

        // ---- crop on the stage ----
        function beginCrop() {
            var item = current();
            if (!item || !preparable(item) || state.kind !== 'image') { return; }
            var value = get(item.occurrence);
            crop.id = item.occurrence;
            crop.rotation = value.rotation;
            crop.selection = isFull(value.crop) ? null : { left: value.crop.left, top: value.crop.top, width: value.crop.width, height: value.crop.height };
            crop.aspect = 'free';
            crop.drag = null;
            state.rotation = crop.rotation;
            state.zoom = false;
            state.crop = crop;
            render();
        }
        function cancelCrop() {
            if (!state.crop) { return; }
            removeLayer();
            state.crop = null;
            var value = get(crop.id);
            state.rotation = value ? value.rotation : 0;
            render();
        }
        function saveCrop() {
            if (!state.crop) { return; }
            var selection = crop.selection && crop.selection.width > .02 && crop.selection.height > .02
                ? crop.selection
                : { left: 0, top: 0, width: 1, height: 1 };
            var id = crop.id;
            removeLayer();
            state.crop = null;
            set(id, { rotation: crop.rotation, crop: selection });
            state.rotation = crop.rotation;
            render();
            if (typeof window.pegasusToast === 'function') { window.pegasusToast('The crop was staged.'); }
        }
        function cropRotate(degrees) {
            if (!state.crop) { return; }
            if (crop.selection) { crop.selection = turnRect(crop.selection, degrees); }
            crop.rotation = normalRotation(crop.rotation + degrees);
            state.rotation = crop.rotation;
            render();
        }
        function cropFull() { if (state.crop) { crop.selection = null; drawSelection(); renderCropTools(); } }
        function cropReset() {
            if (!state.crop) { return; }
            crop.selection = null;
            crop.rotation = 0;
            crop.aspect = 'free';
            if (aspect) { aspect.value = 'free'; }
            state.rotation = 0;
            render();
        }
        function cropAspect(value) {
            crop.aspect = value;
            if (value !== 'free' && crop.selection && crop.layer) {
                var lw = crop.layer.clientWidth || 4, lh = crop.layer.clientHeight || 3;
                var d = crop.selection;
                d.height = d.width * lw / (parseFloat(value) * lh);
                if (d.top + d.height > 1) { d.height = 1 - d.top; d.width = d.height * parseFloat(value) * lh / lw; }
                crop.selection = d;
            }
            drawSelection();
            renderCropTools();
        }
        function renderCropTools() {
            if (cropStatus) {
                cropStatus.textContent = 'Rotation ' + rotationLabel(crop.rotation) + ' · Crop ' + cropLabel(crop.selection || { left: 0, top: 0, width: 1, height: 1 });
            }
            if (aspect && aspect.value !== crop.aspect) { aspect.value = crop.aspect; }
        }
        function placeLayer() {
            if (!state.crop) { return; }
            if (!crop.layer) {
                var layer = document.createElement('div');
                layer.className = 'crop-layer';
                layer.setAttribute('data-viewer-crop-layer', '');
                var selection = document.createElement('div');
                selection.className = 'crop-sel';
                selection.setAttribute('data-viewer-crop-selection', '');
                ['nw', 'ne', 'sw', 'se'].forEach(function (handle) {
                    var element = document.createElement('span');
                    element.className = 'crop-handle crop-handle--' + handle;
                    element.setAttribute('data-crop-handle', handle);
                    selection.appendChild(element);
                });
                layer.appendChild(selection);
                stage.appendChild(layer);
                bindLayer(layer);
                crop.layer = layer;
                crop.box = selection;
            }
            var r = image.getBoundingClientRect();
            var s = stage.getBoundingClientRect();
            crop.layer.style.left = (r.left - s.left) + 'px';
            crop.layer.style.top = (r.top - s.top) + 'px';
            crop.layer.style.width = r.width + 'px';
            crop.layer.style.height = r.height + 'px';
            drawSelection();
        }
        function removeLayer() {
            if (crop.layer) { crop.layer.remove(); }
            crop.layer = null;
            crop.box = null;
            crop.drag = null;
        }
        function drawSelection() {
            if (!crop.box) { return; }
            var d = crop.selection || { left: 0, top: 0, width: 1, height: 1 };
            crop.box.hidden = false;
            crop.box.style.left = (d.left * 100) + '%';
            crop.box.style.top = (d.top * 100) + '%';
            crop.box.style.width = (d.width * 100) + '%';
            crop.box.style.height = (d.height * 100) + '%';
            crop.box.classList.toggle('is-full', !crop.selection);
            renderCropTools();
        }
        function bindLayer(layer) {
            function point(event) {
                var r = layer.getBoundingClientRect();
                return [clamp((event.clientX - r.left) / r.width, 0, 1), clamp((event.clientY - r.top) / r.height, 0, 1)];
            }
            function clampRect(d) {
                d.width = Math.min(d.width, 1); d.height = Math.min(d.height, 1);
                d.left = clamp(d.left, 0, 1 - d.width); d.top = clamp(d.top, 0, 1 - d.height);
                return d;
            }
            layer.addEventListener('pointerdown', function (event) {
                var p = point(event);
                var sel = crop.selection;
                var handle = event.target.getAttribute && event.target.getAttribute('data-crop-handle');
                layer.setPointerCapture(event.pointerId);
                if (handle && sel) {
                    crop.drag = { mode: 'resize', ax: handle.indexOf('w') >= 0 ? sel.left + sel.width : sel.left, ay: handle.indexOf('n') >= 0 ? sel.top + sel.height : sel.top };
                } else if (sel && p[0] >= sel.left && p[0] <= sel.left + sel.width && p[1] >= sel.top && p[1] <= sel.top + sel.height) {
                    crop.drag = { mode: 'move', ox: p[0] - sel.left, oy: p[1] - sel.top, width: sel.width, height: sel.height };
                } else {
                    crop.drag = { mode: 'draw', sx: p[0], sy: p[1] };
                    crop.selection = null;
                }
                event.preventDefault();
                event.stopPropagation();
            });
            layer.addEventListener('pointermove', function (event) {
                var g = crop.drag;
                if (!g) { return; }
                var p = point(event);
                var d;
                if (g.mode === 'move') {
                    d = { left: p[0] - g.ox, top: p[1] - g.oy, width: g.width, height: g.height };
                } else {
                    var ax = g.mode === 'draw' ? g.sx : g.ax, ay = g.mode === 'draw' ? g.sy : g.ay;
                    d = { left: Math.min(ax, p[0]), top: Math.min(ay, p[1]), width: Math.abs(p[0] - ax), height: Math.abs(p[1] - ay) };
                    if (crop.aspect !== 'free') {
                        var A = parseFloat(crop.aspect), lw = layer.clientWidth, lh = layer.clientHeight;
                        d.height = d.width * lw / (A * lh);
                        if (p[1] < ay) { d.top = ay - d.height; }
                    }
                }
                crop.selection = clampRect(d);
                drawSelection();
            });
            var end = function () {
                if (!crop.drag) { return; }
                crop.drag = null;
                if (crop.selection && (crop.selection.width < .02 || crop.selection.height < .02)) { crop.selection = null; }
                drawSelection();
            };
            layer.addEventListener('pointerup', end);
            layer.addEventListener('pointercancel', end);
            layer.addEventListener('click', function (event) { event.stopPropagation(); });
        }

        function onKeydown(event) {
            if (!state.open) { return; }
            if (event.key === 'Escape') {
                event.preventDefault();
                event.stopImmediatePropagation();
                if (state.crop) { cancelCrop(); } else { close(); }
                return;
            }
            if (event.key === 'Tab') {
                var controls = focusable();
                if (!controls.length) { return; }
                var first = controls[0], last = controls[controls.length - 1];
                if (event.shiftKey && (document.activeElement === first || document.activeElement === host)) {
                    event.preventDefault(); last.focus();
                } else if (!event.shiftKey && document.activeElement === last) {
                    event.preventDefault(); first.focus();
                }
                return;
            }
            var inField = event.target && event.target.closest && event.target.closest('input, select, textarea');
            if (event.key === 'Enter' && state.crop && crop.selection) { event.preventDefault(); saveCrop(); return; }
            if (state.crop || inField) { return; }
            if (event.key === 'ArrowRight') { event.preventDefault(); step(1); }
            else if (event.key === 'ArrowLeft') { event.preventDefault(); step(-1); }
            else if (event.key === 'r' || event.key === 'R') { rotate(); }
            else if (event.key === 'z' || event.key === 'Z') { zoom(); }
            else if ((event.key === 'c' || event.key === 'C') && !cropButton.hidden) { beginCrop(); }
        }

        host.querySelector('[data-viewer-close]').addEventListener('click', close);
        host.querySelector('[data-viewer-prev]').addEventListener('click', function () { step(-1); });
        host.querySelector('[data-viewer-next]').addEventListener('click', function () { step(1); });
        rotateButton.addEventListener('click', rotate);
        zoomButton.addEventListener('click', zoom);
        cropButton.addEventListener('click', beginCrop);
        if (snapshotButton) { snapshotButton.addEventListener('click', snapshotVideo); }
        ['loadeddata', 'canplay', 'seeked', 'emptied'].forEach(function (eventName) {
            video.addEventListener(eventName, syncSnapshotButton);
        });
        stage.addEventListener('click', function (event) {
            if (event.target === stage || event.target === image) { if (!state.crop) { zoom(); } }
        });
        inReport.addEventListener('change', function () {
            var item = current();
            var value = item && preparable(item) ? get(item.occurrence) : null;
            if (!value) { return; }
            var wanted = inReport.checked;
            // The box shows what is stored. The post redraws it; Keep editing
            // on the unsaved-changes question, or a refusal, posts nothing.
            inReport.checked = value.inReport;
            toggleInReport(item.occurrence, wanted);
        });
        if (aspect) { aspect.addEventListener('change', function () { cropAspect(aspect.value); }); }
        all(host, '[data-viewer-crop-rotate]').forEach(function (button) {
            button.addEventListener('click', function () { cropRotate(number(button.getAttribute('data-viewer-crop-rotate'), 90)); });
        });
        host.querySelector('[data-viewer-crop-full]').addEventListener('click', cropFull);
        host.querySelector('[data-viewer-crop-reset]').addEventListener('click', cropReset);
        host.querySelector('[data-viewer-crop-save]').addEventListener('click', saveCrop);
        host.querySelector('[data-viewer-crop-cancel]').addEventListener('click', cancelCrop);
        window.pegasusUi.onBackdropClick(host, close);
        window.addEventListener('resize', function () { if (state.open) { fit(); } });

        return {
            get open() { return state.open; },
            get standalone() { return standalone; },
            current: current,
            render: render,
            open: open,
            openDocument: openDocument,
            close: close,
            openCrop: function (id) {
                var trigger = document.querySelector('[data-evidence-item][data-evidence-preparation-occurrence="' + id + '"]')
                    || document.querySelector('[data-preparation-card][data-preparation-occurrence="' + id + '"] [data-evidence-item]');
                if (trigger) {
                    if (!state.open || !current() || current().occurrence !== id) { open(trigger); }
                    beginCrop();
                    return;
                }
                // No tile on the page for it (a card only): open the card's own preview.
                var card = cardsFor(id)[0];
                var value = get(id);
                if (!card || !value) { return; }
                state.items = [{
                    href: value.preview, downloadHref: value.preview, mediaType: 'image/jpeg', kind: 'image',
                    name: (card.querySelector('h3') || {}).textContent || '', thumb: '', tag: '', occurrence: id, excluded: !value.inReport,
                    downloadLabel: downloadDefault, element: null
                }];
                state.invoker = document.activeElement;
                show(0);
                beginCrop();
            }
        };
    }
    // The images window: one named window per Case, so Pop out pressed again
    // brings it forward on the chosen image rather than opening another. A
    // blocked pop-up is not opened here; the link's own target="_blank" runs.
    function openImagesWindow(href) {
        var name = 'pegasus-images-' + new URL(href, window.location.href).pathname;
        var opened = null;
        try { opened = window.open(href, name, 'popup=yes,width=1280,height=900'); } catch (_) { opened = null; }
        if (opened) { try { opened.focus(); } catch (_) { /* a window that cannot be focused is still open */ } }
        return !!opened;
    }
    document.addEventListener('click', function (event) {
        var link = event.target.closest('a[data-images-popout]');
        if (!link || event.defaultPrevented || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey) { return; }
        if (!openImagesWindow(link.href)) { return; }
        event.preventDefault();
        // From the viewer, the window is now the viewing surface: the Case
        // form comes back on screen here.
        if (viewer && viewer.open && link.hasAttribute('data-viewer-popout')) { viewer.close(); }
    });

    function bindViewer(root) {
        var host = root.matches && root.matches('[data-case-viewer]')
            ? root
            : root.querySelector('[data-case-viewer]');
        if (host && host.dataset.viewerBound !== 'true') {
            host.dataset.viewerBound = 'true';
            viewer = buildViewer(host);
            window.pegasusCaseViewer = {
                openDocument: function (options) { viewer.openDocument(options); }
            };
            if (viewer.standalone) {
                // The images window opens on the image Pop out was pressed
                // on, else the first; Close brings the tiles back.
                var start = document.querySelector('[data-evidence-set] [data-evidence-item][data-evidence-start="true"]')
                    || document.querySelector('[data-evidence-set] [data-evidence-item]');
                if (start) { viewer.open(start); }
            }
        }
        all(root, '[data-evidence-item]').forEach(function (trigger) {
            if (trigger.dataset.caseViewerBound === 'true') { return; }
            trigger.dataset.caseViewerBound = 'true';
            trigger.addEventListener('click', function (event) {
                if (!viewer || !previewKind(trigger.getAttribute('data-media-type'))) { return; }
                if (event.target.closest('[data-tile-view], .th-view')) { return; }
                event.preventDefault();
                viewer.open(trigger);
            });
        });
    }

    function bind(root) {
        bindViewer(root);
        bindPreparationCards(root);
    }
    bind(document);
    (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bind);
})();
