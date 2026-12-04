// Progressive enhancement only: every behaviour here is a convenience on top of
// markup that already works without it.
//
// This file exists as a file rather than as inline <script> blocks because the
// deployed Content-Security-Policy is `default-src 'self'` with no nonce or
// hash allowance, so an inline script is silently discarded in Production. The
// enhancements below therefore ran only in Development until they moved here.

// Helpers shared by the page scripts. site.js loads first on every page that
// loads another script, so the others read these from window.pegasusUi.
(function () {
    'use strict';

    // The icon sprite is one static file; each page names its fingerprinted
    // address on <html> (data-icon-sprite), so a glyph drawn here points where
    // the server's own do.
    function iconHref(name) {
        return (document.documentElement.getAttribute('data-icon-sprite') || '') + '#' + name;
    }

    function glyph(name, className) {
        var svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
        svg.setAttribute('class', className);
        svg.setAttribute('aria-hidden', 'true');
        var use = document.createElementNS('http://www.w3.org/2000/svg', 'use');
        use.setAttribute('href', iconHref(name));
        svg.appendChild(use);
        return svg;
    }

    // Makes everything outside the element inert, except siblings matching the
    // optional spare selector. The returned function undoes it.
    function inertOutside(element, spare) {
        var made = [];
        for (var node = element; node && node !== document.body; node = node.parentElement) {
            Array.prototype.forEach.call(node.parentElement.children, function (sibling) {
                if (sibling !== node && !sibling.hasAttribute('inert') && sibling.tagName !== 'SCRIPT'
                    && !(spare && sibling.matches(spare))) {
                    sibling.setAttribute('inert', '');
                    made.push(sibling);
                }
            });
        }
        return function release() {
            made.forEach(function (element) { element.removeAttribute('inert'); });
        };
    }

    // Only what a browser renders without executing it. Anything else is
    // left to the link, which saves it -- the server refuses to disposition
    // it inline either way, so the two agree.
    function previewKind(value) {
        var type = String(value || '').split(';')[0].trim().toLowerCase();
        // SVG is excluded to stay in step with the server's inline rule:
        // it is an image that executes script when navigated to, and these
        // triggers are real links. Anything not listed here is left to the
        // link, which saves it.
        if (type.indexOf('image/') === 0 && type !== 'image/svg+xml') {
            return 'image';
        }
        if (type === 'application/pdf') {
            return 'document';
        }
        return type === 'video/mp4' || type === 'video/quicktime' ? 'video' : '';
    }

    // A click on a backdrop counts only when the press began on it too:
    // a text selection dragged out of the dialog and released on the
    // backdrop fires its click there, and must not close the dialog.
    function onBackdropClick(backdrop, handler) {
        var pressedOnBackdrop = false;
        backdrop.addEventListener('pointerdown', function (event) {
            pressedOnBackdrop = event.target === backdrop;
        });
        backdrop.addEventListener('click', function (event) {
            var pressed = pressedOnBackdrop;
            pressedOnBackdrop = false;
            if (pressed && event.target === backdrop) {
                handler(event);
            }
        });
    }

    // A preview the viewer fetches before it shows it: a rendered report, or
    // the PDF rendering of a Word document. The route answers a rendering
    // still being made with 503 and Retry-After, so the fetch comes back for
    // it twice at that pace, as a gallery tile does. Resolves to a Blob URL
    // and the file name the answer gave; rejects with the words to show.
    function fetchPreview(url) {
        var unavailable = 'Preview unavailable';
        function mediaType(response) {
            return (response.headers.get('content-type') || '').split(';')[0].trim().toLowerCase();
        }
        function refusal(response) {
            if (response.status !== 422 || mediaType(response) !== 'application/problem+json') {
                return Promise.resolve(unavailable);
            }
            return response.json().then(function (problem) {
                return problem && typeof problem.detail === 'string' && problem.detail.trim()
                    ? problem.detail.trim().slice(0, 500)
                    : unavailable;
            }, function () {
                // A malformed refusal is an unexpected response.
                return unavailable;
            });
        }
        function attempt(retries) {
            return fetch(url, { credentials: 'same-origin', headers: { 'X-Pegasus-Document-Preview': '1' } })
                .then(function (response) {
                    var seconds = Number(response.headers.get('retry-after'));
                    if (response.status === 503 && retries < 2 && seconds > 0) {
                        return new Promise(function (resolve) {
                            window.setTimeout(resolve, Math.min(seconds, 30) * 1000);
                        }).then(function () { return attempt(retries + 1); });
                    }
                    if (!response.ok || mediaType(response) !== 'application/pdf') {
                        return refusal(response).then(function (words) { throw { refusal: words }; });
                    }
                    var named = /filename="?([^";]+)"?/i.exec(response.headers.get('content-disposition') || '');
                    return response.blob().then(function (blob) {
                        return { url: URL.createObjectURL(blob), name: named ? named[1] : '' };
                    });
                });
        }
        return attempt(0).catch(function (error) {
            throw new Error(error && error.refusal ? error.refusal : unavailable);
        });
    }

    window.pegasusUi = { glyph: glyph, iconHref: iconHref, inertOutside: inertOutside, previewKind: previewKind, onBackdropClick: onBackdropClick, fetchPreview: fetchPreview };
})();

(function () {
    'use strict';

    // Bounded status pages ask to be reloaded while their state is still
    // moving; the delay is data on the element, so nothing here is inline.
    // The page names a status address (data-status-url), which this asks
    // instead of reloading, and reloads once when nothing is moving any longer.
    var autoRefresh = document.querySelector('[data-auto-refresh]');
    if (autoRefresh) {
        var delay = Number(autoRefresh.getAttribute('data-auto-refresh'));
        if (Number.isFinite(delay) && delay > 0) {
            var statusUrl = autoRefresh.getAttribute('data-status-url');
            // Exactly one pending timer at a time: a page can be sent to the
            // background and brought back any number of times, and every one
            // of those returns re-arms the same timer rather than adding
            // another reload to the pile.
            var timer = 0;
            var schedule = function (action, wait) {
                window.clearTimeout(timer);
                timer = window.setTimeout(action, wait);
            };
            // A page can still be moving while an operator has a form open
            // that a reload would wipe; any element opting in with
            // data-refresh-hold pauses the reload while it is open.
            var reload = function () {
                timer = 0;
                if (document.querySelector('[data-refresh-hold][open]')) {
                    schedule(reload, delay);
                    return;
                }
                window.location.reload();
            };
            // The status answer says whether anything is still moving and how
            // long to wait before asking again. An answer that is not that
            // (a failure, or the sign-in page after the session ended) falls
            // back to a reload after the page's own delay, so a failing
            // status address never asks faster than the page reloaded.
            var asking = false;
            var poll = function () {
                if (asking) { return; }
                asking = true;
                window.clearTimeout(timer);
                timer = 0;
                fetch(statusUrl, { credentials: 'same-origin', cache: 'no-store', headers: { 'Accept': 'application/json' } })
                    .then(function (response) {
                        if (!response.ok) { throw new Error('The status is unavailable.'); }
                        return response.json();
                    })
                    .then(function (state) {
                        asking = false;
                        if (typeof state.moving !== 'boolean') { throw new Error('The status is not understood.'); }
                        // A tab hidden meanwhile asks again when it is shown.
                        if (document.hidden) { return; }
                        if (state.moving) {
                            var wait = Number(state.nextDelayMs);
                            schedule(poll, Number.isFinite(wait) && wait > 0 ? wait : delay);
                        } else {
                            reload();
                        }
                    })
                    .catch(function () {
                        asking = false;
                        if (!document.hidden) { schedule(reload, delay); }
                    });
            };
            // A hidden tab does not poll. Returning to it refreshes immediately
            // instead of showing content that can be a full delay out of date.
            var trackVisibility = function () {
                if (document.hidden) {
                    window.clearTimeout(timer);
                    timer = 0;
                } else {
                    poll();
                }
            };
            document.addEventListener('visibilitychange', trackVisibility);
            if (!document.hidden) {
                schedule(poll, delay);
            }
        }
    }

    // Manual refresh feedback. The label change is the signal; the spin is
    // decoration on top of it, so the feedback still reads correctly under
    // reduced motion or with no CSS at all. Bound per region so a Work
    // Centre fragment adopted by its background refresh keeps the feedback.
    // The feedback ends with the navigation it announces; a page that
    // refreshes in place instead (the Case record) ends it itself with
    // pegasusResetRefresh, kept beside the busy step so the two cannot drift.
    function refreshRegion(form) {
        return form.closest('[data-refresh-region]') || form.parentElement;
    }
    function bindRefreshFeedback(root) {
        root.querySelectorAll('[data-refresh-form]').forEach(function (form) {
            if (form.dataset.refreshBound === 'true') {
                return;
            }
            form.dataset.refreshBound = 'true';
            form.addEventListener('submit', function () {
                var region = refreshRegion(form);
                if (region) {
                    region.classList.add('is-refreshing');
                    region.setAttribute('aria-busy', 'true');
                }
                var label = form.querySelector('[data-refresh-label]');
                if (label) {
                    // The idle wording is the partial's; the reset puts it back.
                    if (!label.dataset.idleLabel) {
                        label.dataset.idleLabel = label.textContent;
                    }
                    label.textContent = 'Refreshing';
                }
                form.querySelectorAll('button').forEach(function (button) {
                    button.disabled = true;
                });
            });
        });
    }
    function resetRefresh(form) {
        var region = refreshRegion(form);
        if (region) {
            region.classList.remove('is-refreshing');
            region.removeAttribute('aria-busy');
        }
        var label = form.querySelector('[data-refresh-label]');
        if (label && label.dataset.idleLabel) {
            label.textContent = label.dataset.idleLabel;
        }
        form.querySelectorAll('button').forEach(function (button) {
            button.disabled = false;
        });
    }
    bindRefreshFeedback(document);
    (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bindRefreshFeedback);
    window.pegasusResetRefresh = resetRefresh;

    // Action feedback: the Refresh button's twin for every action. From the
    // press until the result arrives, the pressed control says what it is
    // doing (its data-busy-label, or the page's default from the layout), the
    // loader glyph turns in place of its icon with the Refresh icon's own
    // spin, and the form's other submit buttons stand aside. The words are
    // the signal and the glyph decorates them, so reduced motion and forced
    // colours lose nothing. A press still waiting after five seconds says
    // "Still …" (the layout's data-busy-still word in front of its own).
    //
    // The pressed button is never disabled: a disabled submitter drops its
    // name and value from the post. A busy form refuses another submit
    // instead, which is the double-submit guard every POST form has.
    //
    // A full-page post ends with its navigation. A script that answers a
    // press in place (case-workspace.js, upload.js) prevents
    // the default, so this listener leaves it alone, and the script starts
    // and ends the state itself through window.pegasusBusy. Such a script
    // ends a success with { done: true }: the button holds a tick and its
    // data-busy-done word (or its own label) for a moment. A page that
    // reloads shows its usual notice instead, so no full-page post is done.
    var busyContents = new WeakMap();
    var busyForms = new WeakMap();
    var busyHolds = new WeakMap();
    var busyStatus = null;
    var STILL_AFTER_MS = 5000;
    var DONE_FOR_MS = 1400;
    function busyWords(control) {
        return control.getAttribute('data-busy-label')
            || document.documentElement.getAttribute('data-busy-label') || '';
    }
    // "Saving…" becomes "Still saving…"; every busy word opens with its verb.
    function stillWords(words) {
        var still = document.documentElement.getAttribute('data-busy-still') || '';
        return still && words ? still + ' ' + words.charAt(0).toLowerCase() + words.slice(1) : '';
    }
    var glyph = window.pegasusUi.glyph;
    function announceBusy(words) {
        if (!busyStatus) {
            busyStatus = document.createElement('span');
            busyStatus.className = 'sr-only';
            busyStatus.setAttribute('role', 'status');
            busyStatus.setAttribute('aria-live', 'polite');
            document.body.appendChild(busyStatus);
        }
        busyStatus.textContent = words;
    }
    function isSubmitControl(element) {
        return (element instanceof HTMLButtonElement || element instanceof HTMLInputElement)
            && element.type === 'submit';
    }
    function defaultSubmitter(form) {
        return Array.prototype.find.call(form.elements, isSubmitControl) || null;
    }
    // Takes the control's own content away and shows a glyph and words in its
    // place. What comes back restores it.
    function takeOver(control, iconName, iconClass, words) {
        var saved = { ariaLabel: control.getAttribute('aria-label'), value: null, nodes: null, label: null, timer: null, form: control.form || null };
        if (control instanceof HTMLSelectElement) {
            // A choice that posts keeps its options; it only stands still.
        } else if (control instanceof HTMLInputElement) {
            saved.value = control.value;
            control.value = words;
        } else {
            var hasText = control.textContent.trim() !== '';
            saved.nodes = document.createDocumentFragment();
            while (control.firstChild) {
                saved.nodes.appendChild(control.firstChild);
            }
            control.appendChild(glyph(iconName, iconClass));
            if (hasText) {
                saved.label = document.createElement('span');
                saved.label.textContent = words;
                control.appendChild(saved.label);
            } else {
                control.setAttribute('aria-label', words);
            }
        }
        return saved;
    }
    function reword(control, saved, words) {
        if (saved.label) {
            saved.label.textContent = words;
        } else if (saved.value !== null) {
            control.value = words;
        } else if (!(control instanceof HTMLSelectElement)) {
            control.setAttribute('aria-label', words);
        }
        announceBusy(words);
    }
    function giveBack(control, saved) {
        if (saved.timer !== null) {
            window.clearTimeout(saved.timer);
        }
        if (saved.nodes) {
            control.textContent = '';
            control.appendChild(saved.nodes);
        } else if (saved.value !== null) {
            control.value = saved.value;
        }
        if (saved.ariaLabel === null) {
            control.removeAttribute('aria-label');
        } else {
            control.setAttribute('aria-label', saved.ariaLabel);
        }
    }
    function startControl(control, words) {
        if (!control) {
            return;
        }
        // A press during the tick is a new action: the tick gives way.
        if (busyHolds.has(control)) {
            finishHold(control);
        }
        if (busyContents.has(control)) {
            return;
        }
        words = words || busyWords(control);
        var saved = takeOver(control, 'icon-loader', 'icon busy-spin', words);
        var still = stillWords(words);
        if (still && !(control instanceof HTMLSelectElement)) {
            saved.timer = window.setTimeout(function () {
                saved.timer = null;
                reword(control, saved, still);
            }, STILL_AFTER_MS);
        }
        busyContents.set(control, saved);
        control.setAttribute('data-busy', '');
        control.setAttribute('aria-busy', 'true');
        if (control instanceof HTMLAnchorElement) {
            control.setAttribute('aria-disabled', 'true');
        }
        announceBusy(words);
    }
    function endControl(control, options) {
        var saved = control ? busyContents.get(control) : null;
        if (!saved) {
            return;
        }
        busyContents.delete(control);
        giveBack(control, saved);
        control.removeAttribute('data-busy');
        control.removeAttribute('aria-busy');
        if (control instanceof HTMLAnchorElement) {
            control.removeAttribute('aria-disabled');
        }
        if (options && options.done) {
            showDone(control.isConnected ? control : replacementFor(control, saved.form), control);
        }
    }
    // The pressed control drawn afresh: a Case action redraws the Case, so
    // the result shows on the button that took the pressed one's place. Most
    // Case forms have no id, so a form is also found by its action.
    function replacementFor(control, form) {
        if (!form) {
            return null;
        }
        var next = (form.id && document.getElementById(form.id)) || null;
        var action = form.getAttribute('action');
        if (!next && action) {
            // A tag row (data-busy-solo) shares its action with the tag form of
            // every other image tile: the form drawn in place of its own is
            // the one naming the same image. Other forms are found by action.
            var image = control.hasAttribute('data-busy-solo') ? form.elements.namedItem('occurrenceId') : null;
            next = Array.prototype.find.call(document.forms, function (candidate) {
                if (candidate.getAttribute('action') !== action) {
                    return false;
                }
                var theirs = image && candidate.elements.namedItem('occurrenceId');
                return !image || (theirs && theirs.value === image.value);
            }) || null;
        }
        if (!(next instanceof HTMLFormElement) || next === form) {
            return null;
        }
        var formaction = control.getAttribute('formaction');
        return Array.prototype.find.call(next.elements, function (element) {
            return isSubmitControl(element) && element.name === control.name && element.value === control.value
                && element.getAttribute('formaction') === formaction;
        }) || null;
    }
    // The tick: the control says its done word (data-busy-done), or keeps its
    // own label, beside the check glyph for a moment, then is itself again.
    function showDone(target, source) {
        if (!target || !target.isConnected || busyContents.has(target) || busyHolds.has(target)
            || target instanceof HTMLSelectElement) {
            return;
        }
        // An icon-only control's own words are its accessible name.
        var own = target instanceof HTMLInputElement
            ? target.value
            : target.textContent.trim() || target.getAttribute('aria-label') || '';
        var words = target.getAttribute('data-busy-done') || source.getAttribute('data-busy-done') || own;
        var saved = takeOver(target, 'icon-check', 'icon busy-done', words);
        saved.timer = window.setTimeout(function () {
            saved.timer = null;
            finishHold(target);
        }, DONE_FOR_MS);
        busyHolds.set(target, saved);
        target.setAttribute('data-busy-complete', '');
        announceBusy(words);
    }
    function finishHold(control) {
        var saved = control ? busyHolds.get(control) : null;
        if (!saved) {
            return;
        }
        busyHolds.delete(control);
        giveBack(control, saved);
        control.removeAttribute('data-busy-complete');
    }
    // words overrides the control's own, for a control that stands in for
    // another: a menu's button while the item pressed inside it loads.
    // A control marked data-busy-solo is one of many that share a form (a
    // tag row of an image tile) and is busy on its own: its form is not held
    // and its siblings neither stand aside nor are refused.
    function startBusy(control, form, words) {
        if (control && control.hasAttribute('data-busy-solo')) {
            startControl(control, words);
            return;
        }
        form = form || (control && control.form) || null;
        if (form && !control) {
            control = defaultSubmitter(form);
        }
        startControl(control, words);
        if (!form) {
            return;
        }
        busyForms.set(form, control);
        form.setAttribute('data-busy-form', '');
        // form.elements includes the buttons tied to the form by form="…",
        // such as a dialog's footer, so they stand aside too.
        Array.prototype.forEach.call(form.elements, function (element) {
            if (element !== control && isSubmitControl(element) && !element.hasAttribute('aria-disabled')) {
                element.setAttribute('aria-disabled', 'true');
                element.setAttribute('data-busy-aside', '');
            }
        });
    }
    // options.done: the action succeeded and the page stayed put, so the
    // control shows its tick. Without it the control is simply itself again.
    function endBusy(target, options) {
        if (!target) {
            return;
        }
        if (target instanceof HTMLFormElement) {
            var control = busyForms.get(target);
            busyForms.delete(target);
            target.removeAttribute('data-busy-form');
            Array.prototype.forEach.call(target.elements, function (element) {
                if (element.hasAttribute('data-busy-aside')) {
                    element.removeAttribute('aria-disabled');
                    element.removeAttribute('data-busy-aside');
                }
            });
            endControl(control, options);
            return;
        }
        if (busyHolds.has(target)) {
            finishHold(target);
            return;
        }
        endControl(target, options);
    }
    window.pegasusBusy = { start: startBusy, end: endBusy };
    // A post made with form.submit() fires no submit event: the pressed
    // control starts the state, and a second press while it runs is refused.
    // True when the form was already busy.
    function startBusyOnce(control, form) {
        if (busyForms.has(form)) {
            return true;
        }
        busyForms.set(form, null);
        startControl(control);
        busyForms.set(form, control);
        form.setAttribute('data-busy-form', '');
        return false;
    }
    window.pegasusBusy.startOnce = startBusyOnce;

    document.addEventListener('submit', function (event) {
        var form = event.target;
        if (form instanceof HTMLFormElement && busyForms.has(form)) {
            event.preventDefault();
            event.stopImmediatePropagation();
        }
    }, true);
    // On window, so it runs after every page script has had its say: a
    // submit a script prevented is either refused or answered in place.
    window.addEventListener('submit', function (event) {
        var form = event.target;
        var submitter = event.submitter || null;
        if (event.defaultPrevented || !(form instanceof HTMLFormElement)) {
            return;
        }
        var method = (submitter && submitter.getAttribute('formmethod')) || form.getAttribute('method') || 'get';
        if (method.toLowerCase() !== 'post' || form.hasAttribute('target')
            || (submitter && submitter.hasAttribute('formtarget'))) {
            return;
        }
        startBusy(submitter || defaultSubmitter(form), form);
    });
    // A page restored from the back/forward cache comes back as it was left,
    // mid-post; it is idle again.
    window.addEventListener('pageshow', function (event) {
        if (!event.persisted) {
            return;
        }
        document.querySelectorAll('[data-busy-form]').forEach(endBusy);
        document.querySelectorAll('[data-busy]').forEach(endBusy);
        document.querySelectorAll('[data-busy-complete]').forEach(endBusy);
        document.querySelectorAll('[data-refresh-form]').forEach(resetRefresh);
    });

    // A link button that navigates shows the busy state a submit does until
    // the next page arrives (v36 item R, 9 October 2026): the Work Centre
    // rows' arrows, the Cases list's Open full Case, a Case's Add evidence and
    // the Next action's control. In-page jumps, downloads, dialog openers and
    // new-window links are not navigations of this kind.
    document.addEventListener('click', function (event) {
        var link = event.target.closest ? event.target.closest('a.btn[href]') : null;
        if (!link || event.defaultPrevented || event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) {
            return;
        }
        var href = link.getAttribute('href') || '';
        if (!href || href.charAt(0) === '#' || link.target || link.hasAttribute('download')
            || link.hasAttribute('data-busy-download') || link.hasAttribute('data-no-busy')
            || link.hasAttribute('data-dialog-open') || link.hasAttribute('data-section-jump')
            || link.getAttribute('aria-disabled') === 'true') {
            return;
        }
        startBusy(link, null);
    });

    // A download answers with a file, not a page, so no navigation ends its
    // busy state. A [data-busy-download] link or form fetches the file
    // instead and hands it to the browser: the state ends when the file
    // arrives, and a refusal shows as a toast rather than a blank page. A
    // refusal's plain-text body is its reason.
    function fileName(response) {
        var disposition = response.headers.get('Content-Disposition') || '';
        var encoded = /filename\*=UTF-8''([^;]+)/i.exec(disposition);
        if (encoded) {
            try { return decodeURIComponent(encoded[1]); } catch (error) { /* fall through */ }
        }
        var plain = /filename="?([^";]+)"?/i.exec(disposition);
        return plain ? plain[1] : '';
    }
    function busyDownload(control, form, url, init) {
        startBusy(control, form);
        var done = false;
        var failed = (control && control.getAttribute('data-busy-download-failed'))
            || (form && form.getAttribute('data-busy-download-failed')) || '';
        init.credentials = 'same-origin';
        init.headers = { 'X-Requested-With': 'fetch' };
        return fetch(url, init).then(function (response) {
            var type = response.headers.get('Content-Type') || '';
            if (!response.ok || type.indexOf('text/') === 0 && !/attachment/i.test(response.headers.get('Content-Disposition') || '')) {
                return response.text().then(function (text) {
                    var reason = type.indexOf('text/plain') === 0 ? text.trim() : '';
                    throw { refusal: reason || failed };
                });
            }
            return response.blob().then(function (blob) {
                var href = URL.createObjectURL(blob);
                var save = document.createElement('a');
                save.href = href;
                save.download = fileName(response);
                document.body.appendChild(save);
                save.click();
                save.remove();
                done = true;
                window.setTimeout(function () { URL.revokeObjectURL(href); }, 60000);
            });
        }).catch(function (error) {
            if (typeof window.pegasusToast === 'function') {
                // Only the server's own reason is shown; a network failure's
                // browser text is not operator wording.
                window.pegasusToast(error && error.refusal || failed, 'danger');
            }
        }).finally(function () {
            endBusy(form || control, { done: done });
        });
    }
    document.addEventListener('click', function (event) {
        var link = event.target.closest && event.target.closest('a[data-busy-download]');
        if (!link || event.defaultPrevented || event.button !== 0
            || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) {
            return;
        }
        event.preventDefault();
        if (busyContents.has(link)) {
            return;
        }
        busyDownload(link, null, link.href, { method: 'GET' });
    });
    // A form whose other buttons save (the Case list's presets) marks only its
    // download buttons.
    document.addEventListener('submit', function (event) {
        var form = event.target;
        var submitter = event.submitter || null;
        if (!(form instanceof HTMLFormElement) || event.defaultPrevented
            || !(form.hasAttribute('data-busy-download')
                || submitter && submitter.hasAttribute('data-busy-download'))) {
            return;
        }
        event.preventDefault();
        var url = (submitter && submitter.getAttribute('formaction')) || form.action;
        busyDownload(submitter || defaultSubmitter(form), form, url, {
            method: 'POST',
            body: new FormData(form, submitter && submitter.name ? submitter : undefined)
        });
    });

    // Copy a support reference, or a Case/PO (Search's preview). Without script
    // the value is still selectable text, which is why the button is rendered
    // hidden and revealed here rather than shipped as a control that might do
    // nothing. A preview swapped in later binds through pegasusMountBinders.
    function bindCopyButtons(root) {
        root.querySelectorAll('[data-copy-target]').forEach(function (button) {
            var source = document.getElementById(button.getAttribute('data-copy-target'));
            if (!source || !navigator.clipboard || button.dataset.copyBound === 'true') {
                return;
            }

            button.dataset.copyBound = 'true';
            button.hidden = false;
            // A button with an icon says Copied in its [data-copy-label], so the
            // icon stays; an icon-only one ([data-copy-quiet]) says it in its title.
            var label = button.querySelector('[data-copy-label]');
            button.addEventListener('click', function () {
                navigator.clipboard.writeText(source.textContent.trim()).then(function () {
                    if (button.hasAttribute('data-copy-quiet')) {
                        var title = button.getAttribute('title');
                        button.setAttribute('title', 'Copied');
                        window.setTimeout(function () { button.setAttribute('title', title || ''); }, 2000);
                        return;
                    }
                    var target = label || button;
                    var original = target.textContent;
                    target.textContent = 'Copied';
                    window.setTimeout(function () { target.textContent = original; }, 2000);
                });
            });
        });
    }
    bindCopyButtons(document);
    (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bindCopyButtons);

    // Show / Hide a password (sign in, v30 item J). Without script the field
    // is an ordinary password field, which is why the control ships hidden.
    function bindPasswordReveal(root) {
        root.querySelectorAll('[data-password-reveal]').forEach(function (button) {
            var input = document.getElementById(button.getAttribute('aria-controls'));
            if (!input || button.dataset.revealBound === 'true') {
                return;
            }
            button.dataset.revealBound = 'true';
            button.hidden = false;
            button.addEventListener('click', function () {
                var show = input.type === 'password';
                input.type = show ? 'text' : 'password';
                button.textContent = show ? 'Hide' : 'Show';
                button.setAttribute('aria-label', show ? 'Hide password' : 'Show password');
                button.setAttribute('aria-pressed', String(show));
            });
        });
    }
    bindPasswordReveal(document);
    (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bindPasswordReveal);

    // Scoped edits expire unless the operator is actively keeping the edit
    // session open. Each marked form carries only its existing antiforgery
    // value and opaque lease token; the server owns the record and actor
    // resolution. A failed renewal stops rather than silently continuing with
    // an edit the operator can no longer save. A hidden tab keeps beating:
    // the operator's unsaved edit is still open, and a scope that stops being
    // renewed is exactly what the server reads as an abandoned window. The
    // browser throttles a hidden tab's timers, so the beat on becoming
    // visible again settles whatever phase the throttling left.
    function bindEditScopeHeartbeats(root) {
        root.querySelectorAll('form[data-edit-heartbeat][data-edit-heartbeat-status]').forEach(function (form) {
            if (form.dataset.editHeartbeatBound === 'true') {
                return;
            }
            form.dataset.editHeartbeatBound = 'true';

            var status = document.getElementById(form.getAttribute('data-edit-heartbeat-status'));
            var stopped = false;
            var timer = 0;
            var stop = function (message) {
                stopped = true;
                window.clearInterval(timer);
                if (status) {
                    status.textContent = message;
                    status.hidden = false;
                }
            };
            var heartbeat = function () {
                if (stopped || typeof window.fetch !== 'function') {
                    return;
                }

                window.fetch(form.action, {
                    method: 'POST',
                    body: new FormData(form),
                    credentials: 'same-origin',
                    redirect: 'manual'
                }).then(function (response) {
                    // A redirect answer (not followed) is the sign-in page:
                    // the session has ended, so stop beating without a message.
                    if (response.type === 'opaqueredirect') {
                        stopped = true;
                        window.clearInterval(timer);
                        document.removeEventListener('visibilitychange', onVisible);
                        return;
                    }
                    if (response.ok) {
                        return;
                    }
                    response.text().then(function (message) {
                        stop(message.replace(/^"|"$/g, '').replace(/\\"/g, '"')
                            || 'Editing this record has ended. Reload it before making further changes.');
                    });
                }).catch(function () {
                    // A transient network failure does not prove the lease has
                    // ended; retry on the next scheduled renewal.
                });
            };

            timer = window.setInterval(heartbeat, 60000);
            form.addEventListener('submit', function () {
                stopped = true;
                window.clearInterval(timer);
            });
            function onVisible() {
                if (!document.hidden) {
                    heartbeat();
                }
            }
            document.addEventListener('visibilitychange', onVisible);
        });
    }
    bindEditScopeHeartbeats(document);
    (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bindEditScopeHeartbeats);

    // Global drop safety net. Without this, a file dropped anywhere off a
    // dropzone's own listeners below — the heading, a panel border, released
    // a beat early while still moving — is unhandled, and the browser's
    // default action navigates the whole tab to the dropped file, losing the
    // page. A dropzone's own listener runs first (event bubbling) and calls
    // preventDefault() itself, so this only ever catches a drop nothing more
    // specific already handled.
    document.addEventListener('dragover', function (event) {
        if (!event.defaultPrevented) {
            event.preventDefault();
        }
    });
    document.addEventListener('drop', function (event) {
        if (!event.defaultPrevented) {
            event.preventDefault();
        }
    });


}());


// Inspect-at choices fill the ordinary form-associated address
// input. The input remains the no-script editing path. The cells stay where
// they are: reading and editing show the same fields (23 September 2026).
(function () {
    function bind(root) {
        root.querySelectorAll('[data-inspection-address-choice]').forEach(function (select) {
            if (select.dataset.inspectionAddressBound === 'true') return;
            var input = document.querySelector('[data-inspection-address-input]');
            if (!input) return;

            select.dataset.inspectionAddressBound = 'true';
            function choose() {
                var option = select.options[select.selectedIndex];
                if (!option) return;
                if (option.value === 'ManualEntry') {
                    // Manual entry is no address of its own: the box keeps
                    // what it holds, selected to type over, and nothing is
                    // saved until an address is typed. Emptying the
                    // box here would save the Case with no address.
                    input.focus();
                    input.select();
                    return;
                }
                input.value = option.dataset.address || '';
            }
            select.addEventListener('change', choose);
        });
    }
    bind(document);
    (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bind);
})();

// A filter form marked data-auto-submit submits itself when any of
// its selects change; the noscript Apply button covers the rest. A search
// input in the same form submits itself too, 300ms after the last keystroke,
// skipping a submit when the reload's own value has not actually changed.
(function () {
    document.querySelectorAll('form[data-auto-submit]').forEach(function (form) {
        form.addEventListener('change', function (event) {
            if (event.target instanceof HTMLSelectElement) {
                form.submit();
            }
        });

        var search = form.querySelector('input[type="search"]');
        if (!search) {
            return;
        }
        var lastSubmittedValue = search.value;
        var debounce = null;
        search.addEventListener('input', function () {
            if (debounce) {
                window.clearTimeout(debounce);
            }
            debounce = window.setTimeout(function () {
                debounce = null;
                if (search.value !== lastSubmittedValue) {
                    lastSubmittedValue = search.value;
                    form.submit();
                }
            }, 300);
        });
    });
})();

(function () {
    // Dialogs built as div backdrops ([data-dialog="<id>"]): open from any
    // [data-dialog-open="<id>"] control, close on [data-dialog-close], Escape,
    // or a backdrop click, contain focus while open, set `inert` on the
    // application shell so nothing behind the dialog is reachable, and return
    // focus to the invoking control. This lives here rather than beside the
    // markup because the deployed Content-Security-Policy discards inline
    // scripts.
    // While a dialog is open everything outside it is inert. A dialog may be
    // rendered anywhere in the page (a Case page's reason dialogs live inside
    // the shell), so inert is set on the siblings of each of its ancestors up
    // to body - never on an ancestor - and exactly those elements are
    // released on close. Other [data-dialog] elements are never inerted by
    // this: a dialog that auto-opens on load (a settings dialog) is commonly a
    // sibling of further action dialogs it triggers (the Accounts Delete
    // confirmation), and marking a closed sibling inert would leave it
    // unusable the moment it opens on top; `hidden` already keeps a closed
    // backdrop dialog out of the tab order and off screen. A
    // module-level stack of currently-open dialogs tracks which one is
    // topmost, so a stacked open (a confirm dialog nested inside settings,
    // or an action dialog opened from a sibling settings dialog) leaves the
    // dialog beneath it open but unresponsive to Escape/Tab until the one on
    // top closes.
    // The Case viewer's host is spared too: a document opened from inside a
    // dialog (the Send report composer's Files rows, v48) shows over it and
    // must stay reachable. So is the evidence viewer, which an e-mail's files
    // open over its dialog on the Inbox and a Triage Case.
    function inertOutside(dialog) {
        return window.pegasusUi.inertOutside(dialog, '[data-dialog], [data-case-viewer-host], [data-evidence-viewer]');
    }

    var dialogOpeners = {};
    var openDialogStack = [];

    function bindBackdropDialogs(root) {
        root.querySelectorAll('[data-dialog]').forEach(function (dialog) {
            if (dialog.dataset.dialogBound === 'true') {
                return;
            }
            dialog.dataset.dialogBound = 'true';

            var dialogId = dialog.getAttribute('data-dialog') || dialog.id;
            var release = null;
            var invoker = null;
            var wasInertOnOpen = false;

            // A hidden input (the antiforgery token) matches the selector but
            // cannot take focus; focusing it leaves focus on the invoking control,
            // which is about to become inert and lose it to body. Links are
            // a[href]: a bare [href] also matched an icon's SVG <use>, which
            // then stood as the last control, so Tab from a last icon button
            // left the dialog instead of wrapping.
            function focusable() {
                return Array.prototype.filter.call(
                    dialog.querySelectorAll('button, a[href], input, select, textarea, [tabindex]:not([tabindex="-1"])'),
                    function (element) {
                        return !element.disabled && !element.hidden && element.type !== 'hidden' && element.getClientRects().length > 0;
                    });
            }

            // The Account, command palette and Report a problem dialogs are
            // empty backdrops carrying data-dialog-fragment: the first open
            // fetches their content and binds it, so a page does not carry
            // their markup. A failed fetch opens nothing and the next open
            // asks again.
            var loading = null;
            var loadingAbort = null;

            function load() {
                if (!dialog.hasAttribute('data-dialog-fragment')) {
                    return Promise.resolve();
                }
                if (!loading) {
                    var abort = loadingAbort = new AbortController();
                    loading = fetch(dialog.getAttribute('data-dialog-fragment'), {
                        credentials: 'same-origin',
                        cache: 'no-store',
                        headers: { 'Accept': 'text/html' },
                        signal: abort.signal
                    })
                        .then(function (response) {
                            if (!response.ok || response.redirected || !(response.headers.get('Content-Type') || '').includes('text/html')) {
                                throw new Error('dialog: ' + response.status);
                            }
                            return response.text();
                        })
                        .then(function (html) {
                            var parsed = new DOMParser().parseFromString(html, 'text/html');
                            dialog.replaceChildren.apply(dialog, Array.prototype.map.call(parsed.body.children, function (node) {
                                return document.importNode(node, true);
                            }));
                            dialog.removeAttribute('data-dialog-fragment');
                            // A backdrop given data-dialog-fragment again (the
                            // photo-link composer, one backdrop for many links)
                            // fetches that one next.
                            loading = null;
                            bindCloseControls();
                            (window.pegasusMountBinders || []).forEach(function (bind) { bind(dialog); });
                        })
                        .catch(function (error) {
                            // An abandoned read leaves the one that replaced it alone.
                            if (loadingAbort === abort) {
                                loading = null;
                            }
                            throw error;
                        });
                }
                return loading;
            }

            // Gives up a read still on its way: nothing it answers is drawn, and
            // the next load asks again.
            function abandonLoad() {
                if (loadingAbort) {
                    loadingAbort.abort();
                    loadingAbort = null;
                }
                loading = null;
            }

            function open(source) {
                if (dialog.hasAttribute('data-dialog-fragment')) {
                    load().then(function () {
                        if (dialog.hidden) {
                            openLoaded(source);
                        }
                    }, function () { /* the next open asks again */ });
                    return;
                }
                openLoaded(source);
            }

            function openLoaded(source) {
                invoker = source;
                // A dialog opened as a sibling of an already-open dialog (the
                // Accounts settings dialog auto-opens, and Disable/Delete are
                // its siblings) may still carry `inert` from before this
                // fix, or from markup outside this module's control; clear
                // it so the dialog being opened is always reachable, and
                // remember whether to restore it on close.
                wasInertOnOpen = dialog.hasAttribute('inert');
                if (wasInertOnOpen) {
                    dialog.removeAttribute('inert');
                }
                dialog.hidden = false;
                release = inertOutside(dialog);
                openDialogStack.push(dialog);
                document.addEventListener('keydown', onKeydown, true);
                var items = focusable();
                var initial = dialog.querySelector('[data-dialog-initial-focus]')
                    || items.find(function (element) { return element.matches('input, select, textarea'); })
                    || items[0];
                if (initial) {
                    initial.focus();
                }
                dialog.dispatchEvent(new CustomEvent('pegasus:dialog-open', { bubbles: true }));
            }

            function close() {
                dialog.hidden = true;
                if (release) {
                    release();
                    release = null;
                }
                if (wasInertOnOpen) {
                    dialog.setAttribute('inert', '');
                    wasInertOnOpen = false;
                }
                var stackIndex = openDialogStack.indexOf(dialog);
                if (stackIndex !== -1) {
                    openDialogStack.splice(stackIndex, 1);
                }
                document.removeEventListener('keydown', onKeydown, true);
                if (invoker) {
                    invoker.focus();
                }
                dialog.dispatchEvent(new CustomEvent('pegasus:dialog-close', { bubbles: true }));
            }

            function cancel() {
                var cancelFormId = dialog.getAttribute('data-dialog-cancel-form');
                var cancelForm = cancelFormId && document.getElementById(cancelFormId);
                if (!cancelForm) {
                    return false;
                }
                if (typeof cancelForm.requestSubmit === 'function') {
                    cancelForm.requestSubmit();
                } else {
                    cancelForm.submit();
                }
                return true;
            }

            dialog.pegasusClose = close;
            dialog.pegasusOpen = open;
            dialog.pegasusLoad = load;
            dialog.pegasusAbandonLoad = abandonLoad;

            function onKeydown(event) {
                // Every open dialog keeps its own document-level listener
                // (registered in open(), above), so with two dialogs open at
                // once both would otherwise react to the same keystroke.
                // Only the topmost dialog in the stack may handle Escape or
                // trap Tab; a dialog further down waits until it is on top
                // again.
                if (openDialogStack[openDialogStack.length - 1] !== dialog) {
                    return;
                }
                // A viewer over a dialog -- the Case's, or the evidence
                // viewer -- owns the keys while it shows (v48 item F, v54
                // D11): Escape closes the viewer first, then the dialog.
                if (document.body.classList.contains('has-viewer')) {
                    return;
                }
                if (event.key === 'Escape') {
                    // A field that owns its Escape (a Files row's Rename box,
                    // which puts the name back) handles it; the dialog stays.
                    if (event.target instanceof Element && event.target.closest('[data-own-escape]')) {
                        return;
                    }
                    event.preventDefault();
                    if (cancel()) {
                        return;
                    }
                    close();
                    return;
                }
                if (event.key !== 'Tab') {
                    return;
                }
                var items = focusable();
                if (items.length === 0) {
                    return;
                }
                var first = items[0];
                var last = items[items.length - 1];
                var active = document.activeElement;
                if (active && items.indexOf(active) === -1) {
                    // Focus on something outside the Tab order, such as the heading
                    // that took the initial focus: held where no control lies the
                    // way the browser would go, which is out of the dialog.
                    var side = event.shiftKey ? Node.DOCUMENT_POSITION_PRECEDING : Node.DOCUMENT_POSITION_FOLLOWING;
                    if (!items.some(function (item) { return active.compareDocumentPosition(item) & side; })) {
                        event.preventDefault();
                        (event.shiftKey ? last : first).focus();
                    }
                } else if (event.shiftKey && document.activeElement === first) {
                    event.preventDefault();
                    last.focus();
                } else if (!event.shiftKey && document.activeElement === last) {
                    event.preventDefault();
                    first.focus();
                }
            }

            function bindCloseControls() {
                dialog.querySelectorAll('[data-dialog-close]').forEach(function (control) {
                    // A nested dialog's own controls close only that dialog; the
                    // parent must keep its unsaved values when a confirmation is cancelled.
                    if (control.closest('[data-dialog]') !== dialog || control.dataset.dialogCloseBound === 'true') {
                        return;
                    }
                    control.dataset.dialogCloseBound = 'true';
                    control.addEventListener('click', close);
                });
            }
            bindCloseControls();

            window.pegasusUi.onBackdropClick(dialog, function () {
                if (cancel()) {
                    return;
                }
                close();
            });

            dialogOpeners[dialogId] = open;
        });
        bindDialogOpeners(root);
        root.querySelectorAll('[data-dialog-open-on-load="true"]').forEach(function (dialog) {
            if (dialog.pegasusOpen && dialog.dataset.dialogAutoOpened !== 'true') {
                dialog.dataset.dialogAutoOpened = 'true';
                dialog.pegasusOpen();
            }
        });
    }

    // The openers are bound by root rather than once over the document, so a
    // lazily mounted Case section's controls open their dialog too.
    function bindDialogOpeners(root) {
        root.querySelectorAll('[data-dialog-open]').forEach(function (control) {
            if (control.dataset.dialogOpenBound === 'true') {
                return;
            }
            var open = dialogOpeners[control.getAttribute('data-dialog-open')];
            if (!open) {
                return;
            }
            control.dataset.dialogOpenBound = 'true';
            control.addEventListener('click', function (event) {
                if (control.matches('a[href]')) {
                    event.preventDefault();
                }
                open(control);
            });
        });
    }
    bindBackdropDialogs(document);
    (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bindBackdropDialogs);

    // Evidence viewer ([data-evidence-viewer]): preview an evidence
    // image, PDF or admitted video over the page instead of navigating away
    // from the case.
    // Modelled on the reason-dialog block above and sharing its contract --
    // initial focus, focus containment, Escape, focus return -- with paging
    // added. Every trigger is a real link, so with no script a click still
    // opens the file exactly as it did before.
    (function () {
        var viewer = document.querySelector('[data-evidence-viewer]');
        if (!viewer) {
            return;
        }

        var stage = viewer.querySelector('[data-evidence-stage]');
        var image = viewer.querySelector('[data-evidence-image]');
        var frame = viewer.querySelector('[data-evidence-document]');
        var video = viewer.querySelector('[data-evidence-video]');
        var caption = viewer.querySelector('[data-evidence-name]');
        var position = viewer.querySelector('[data-evidence-position]');
        var download = viewer.querySelector('[data-evidence-download]');
        var previous = viewer.querySelector('[data-evidence-previous]');
        var following = viewer.querySelector('[data-evidence-next]');

        var items = [];
        var index = 0;
        var invoker = null;

        var previewKind = window.pegasusUi.previewKind;

        // Links are a[href], as in the dialogs above: a bare [href] matched an
        // icon's <use>, which then stood as the last control, so Tab from Next
        // left the viewer instead of wrapping. A control inside a hidden part
        // (the pre-Case tools) has no box and is passed over.
        function focusable() {
            return Array.prototype.filter.call(
                viewer.querySelectorAll('button, a[href], input, select, textarea, [tabindex]:not([tabindex="-1"])'),
                function (element) {
                    return !element.disabled && !element.hidden && element.type !== 'hidden' && element.getClientRects().length > 0;
                });
        }

        function settle() {
            stage.removeAttribute('aria-busy');
            stage.classList.remove('is-loading');
        }

        function show(at) {
            var item = items[at];
            if (!item) {
                return;
            }
            index = at;
            var kind = previewKind(item.getAttribute('data-media-type'));
            var href = item.getAttribute('href');
            var fileName = item.getAttribute('data-file-name') || '';

            // The design contract calls for an explicit loading state. It is
            // shown, not said: aria-busy plus the same class-driven treatment
            // the manual refresh feedback above uses.
            stage.setAttribute('aria-busy', 'true');
            stage.classList.add('is-loading');

            image.hidden = kind !== 'image';
            frame.hidden = kind !== 'document';
            video.hidden = kind !== 'video';
            if (kind === 'image') {
                frame.removeAttribute('src');
                video.removeAttribute('src');
                image.alt = fileName;
                image.src = href;
            } else if (kind === 'document') {
                image.removeAttribute('src');
                video.removeAttribute('src');
                frame.title = fileName;
                frame.src = href;
            } else {
                image.removeAttribute('src');
                frame.removeAttribute('src');
                video.src = href;
                video.load();
            }

            caption.textContent = fileName;
            position.textContent = (index + 1) + ' / ' + items.length;
            download.href = item.getAttribute('data-download-href') || href;
            download.setAttribute('download', fileName);
            previous.disabled = index === 0;
            following.disabled = index === items.length - 1;
            showPreCase(item, kind);
        }

        // Pre-Case crop and tag (v26): an image on an image record, a Triage or
        // an Unidentified item carries data-precase-asset. The recorded rotation
        // is shown on the stage; Crop draws a frame over the image (fractions of
        // the rotated image, as a Case crop is); Apply and Clear post to the one
        // owner; Cancel leaves crop mode; the Tag select and chip × post a tag.
        var preCaseTools = viewer.querySelector('[data-precase-tools]');
        var preCaseCropForm = viewer.querySelector('[data-precase-crop-form]');
        var preCaseTagForm = viewer.querySelector('[data-precase-tag-form]');
        var preCaseCropping = null;

        function preCaseRotation() {
            if (stage.classList.contains('rot-90')) { return 90; }
            if (stage.classList.contains('rot-180')) { return 180; }
            return stage.classList.contains('rot-270') ? 270 : 0;
        }

        function endPreCaseCrop() {
            if (preCaseCropping) {
                preCaseCropping.layer.remove();
                preCaseCropping = null;
            }
            if (preCaseTools) {
                preCaseTools.querySelector('[data-precase-view]').hidden = false;
                preCaseTools.querySelector('[data-precase-cropping]').hidden = true;
            }
            drawPreCaseView(preCaseItem());
        }

        // The recorded crop, drawn over the image as it is shown (after the
        // recorded rotation) and shading what the crop leaves out: the same
        // region the tile renders. It is a picture, not a control; Crop replaces
        // it with the editable frame.
        var preCaseView = null;

        function removePreCaseView() {
            if (preCaseView) {
                preCaseView.remove();
                preCaseView = null;
            }
        }

        function drawPreCaseView(item) {
            removePreCaseView();
            if (!item || image.hidden || preCaseCropping) {
                return;
            }
            var stored = (item.getAttribute('data-precase-crop') || '').split(',').map(Number);
            if (stored.length !== 4 || stored.some(function (value) { return isNaN(value); })) {
                return;
            }
            var host = stage.parentElement;
            var layer = document.createElement('div');
            layer.className = 'precase-crop-layer precase-crop-layer--view';
            layer.setAttribute('data-precase-crop-view', '');
            layer.setAttribute('aria-hidden', 'true');
            var selection = document.createElement('div');
            selection.className = 'precase-crop-selection';
            selection.style.left = (stored[0] * 100) + '%';
            selection.style.top = (stored[1] * 100) + '%';
            selection.style.width = (stored[2] * 100) + '%';
            selection.style.height = (stored[3] * 100) + '%';
            layer.appendChild(selection);
            host.appendChild(layer);
            preCaseView = layer;
            function place() {
                if (preCaseView !== layer) {
                    return;
                }
                var bounds = image.getBoundingClientRect();
                var hostBounds = host.getBoundingClientRect();
                layer.style.left = (bounds.left - hostBounds.left + host.scrollLeft) + 'px';
                layer.style.top = (bounds.top - hostBounds.top + host.scrollTop) + 'px';
                layer.style.width = bounds.width + 'px';
                layer.style.height = bounds.height + 'px';
            }
            if (image.complete && image.naturalWidth) {
                place();
            } else {
                image.addEventListener('load', place, { once: true });
            }
            window.requestAnimationFrame(place);
        }

        function showPreCase(item, kind) {
            if (!preCaseTools) {
                return;
            }
            endPreCaseCrop();
            var asset = kind === 'image' ? item.getAttribute('data-precase-asset') : null;
            preCaseTools.hidden = !asset;
            if (!asset) {
                return;
            }
            stage.classList.remove('rot-90', 'rot-180', 'rot-270');
            var rotation = item.getAttribute('data-precase-rotation');
            if (rotation && rotation !== '0') {
                stage.classList.add('rot-' + rotation);
            }
            var cropState = preCaseTools.querySelector('[data-precase-crop-state]');
            cropState.textContent = item.getAttribute('data-precase-crop') || (rotation && rotation !== '0') ? 'Cropped' : '';
            var tagList = preCaseTools.querySelector('[data-precase-tag-list]');
            var select = preCaseTools.querySelector('[data-precase-tag-select]');
            var applied = (item.getAttribute('data-precase-tags') || '').split(',').filter(Boolean);
            tagList.textContent = '';
            Array.prototype.forEach.call(select.options, function (option) {
                if (!option.value) {
                    return;
                }
                var on = applied.indexOf(option.value) >= 0;
                option.hidden = on;
                if (on) {
                    var chip = document.createElement('span');
                    chip.className = 'tag-chip tag-chip--' + (option.getAttribute('data-colour') || 'grey');
                    chip.textContent = option.textContent;
                    var remove = document.createElement('button');
                    remove.type = 'button';
                    remove.className = 'precase-tag-remove';
                    remove.setAttribute('aria-label', 'Remove tag ' + option.textContent);
                    remove.setAttribute('data-precase-tag-remove', option.value);
                    remove.setAttribute('data-busy-label', (preCaseTools && preCaseTools.getAttribute('data-busy-tagging')) || '');
                    remove.textContent = '×';
                    chip.appendChild(remove);
                    tagList.appendChild(chip);
                }
            });
            select.value = '';
            drawPreCaseView(item);
        }

        function preCaseItem() {
            var item = items[index];
            return item && item.getAttribute('data-precase-asset') ? item : null;
        }

        function fraction(value) {
            return Math.round(Math.min(1, Math.max(0, value)) * 1e7) / 1e7;
        }

        function beginPreCaseCrop() {
            var item = preCaseItem();
            if (!item || image.hidden) {
                return;
            }
            endPreCaseCrop();
            removePreCaseView();
            // The frame is drawn over the image as it is shown (after the view's
            // rotation), outside the rotated stage, so its fractions are of the
            // rotated image exactly as a Case crop's are.
            var host = stage.parentElement;
            var bounds = image.getBoundingClientRect();
            var hostBounds = host.getBoundingClientRect();
            var layer = document.createElement('div');
            layer.className = 'precase-crop-layer';
            layer.setAttribute('data-precase-crop-layer', '');
            layer.style.left = (bounds.left - hostBounds.left + host.scrollLeft) + 'px';
            layer.style.top = (bounds.top - hostBounds.top + host.scrollTop) + 'px';
            layer.style.width = bounds.width + 'px';
            layer.style.height = bounds.height + 'px';
            var selection = document.createElement('div');
            selection.className = 'precase-crop-selection';
            selection.hidden = true;
            layer.appendChild(selection);
            host.appendChild(layer);
            preCaseCropping = { layer: layer, selection: selection, frame: null };
            var stored = (item.getAttribute('data-precase-crop') || '').split(',').map(Number);
            if (stored.length === 4 && stored.every(function (value) { return !isNaN(value); })) {
                drawPreCaseFrame({ left: stored[0], top: stored[1], width: stored[2], height: stored[3] });
            }
            var start = null;
            layer.addEventListener('pointerdown', function (event) {
                var rect = layer.getBoundingClientRect();
                start = { x: (event.clientX - rect.left) / rect.width, y: (event.clientY - rect.top) / rect.height };
                layer.setPointerCapture(event.pointerId);
                event.preventDefault();
            });
            layer.addEventListener('pointermove', function (event) {
                if (!start) {
                    return;
                }
                var rect = layer.getBoundingClientRect();
                var x = fraction((event.clientX - rect.left) / rect.width);
                var y = fraction((event.clientY - rect.top) / rect.height);
                drawPreCaseFrame({
                    left: fraction(Math.min(start.x, x)),
                    top: fraction(Math.min(start.y, y)),
                    width: fraction(Math.abs(x - start.x)),
                    height: fraction(Math.abs(y - start.y))
                });
            });
            layer.addEventListener('pointerup', function () { start = null; });
            preCaseTools.querySelector('[data-precase-view]').hidden = true;
            preCaseTools.querySelector('[data-precase-cropping]').hidden = false;
        }

        function drawPreCaseFrame(frame) {
            if (!preCaseCropping) {
                return;
            }
            preCaseCropping.frame = frame;
            var selection = preCaseCropping.selection;
            selection.hidden = !(frame.width > 0 && frame.height > 0);
            selection.style.left = (frame.left * 100) + '%';
            selection.style.top = (frame.top * 100) + '%';
            selection.style.width = (frame.width * 100) + '%';
            selection.style.height = (frame.height * 100) + '%';
        }

        // Both post with submit(), which fires no submit event, so the
        // pressed control starts its own busy state; the page load ends it.
        function postPreCaseCrop(clear, control) {
            var item = preCaseItem();
            if (!item || !preCaseCropForm || (window.pegasusBusy && window.pegasusBusy.startOnce(control, preCaseCropForm))) {
                return;
            }
            var frame = preCaseCropping && preCaseCropping.frame;
            if (!clear && !(frame && frame.width > 0 && frame.height > 0)) {
                frame = { left: 0, top: 0, width: 1, height: 1 };
            }
            if (!clear) {
                frame.width = fraction(Math.min(frame.width, 1 - frame.left));
                frame.height = fraction(Math.min(frame.height, 1 - frame.top));
            }
            preCaseCropForm.elements.intakeAssetId.value = item.getAttribute('data-precase-asset');
            preCaseCropForm.elements.expectedVersion.value = item.getAttribute('data-precase-version') || '0';
            preCaseCropForm.elements.rotation.value = clear ? '0' : String(preCaseRotation());
            preCaseCropForm.elements.clear.value = clear ? 'true' : 'false';
            preCaseCropForm.elements.cropLeft.value = clear ? '' : String(frame.left);
            preCaseCropForm.elements.cropTop.value = clear ? '' : String(frame.top);
            preCaseCropForm.elements.cropWidth.value = clear ? '' : String(frame.width);
            preCaseCropForm.elements.cropHeight.value = clear ? '' : String(frame.height);
            preCaseCropForm.submit();
        }

        function postPreCaseTag(tagId, applied, control) {
            var item = preCaseItem();
            if (!item || !preCaseTagForm || !tagId || (window.pegasusBusy && window.pegasusBusy.startOnce(control, preCaseTagForm))) {
                return;
            }
            preCaseTagForm.elements.intakeAssetId.value = item.getAttribute('data-precase-asset');
            preCaseTagForm.elements.tagId.value = tagId;
            preCaseTagForm.elements.applied.value = applied ? 'true' : 'false';
            preCaseTagForm.submit();
        }

        if (preCaseTools) {
            // Turning the view moves the image under the recorded frame, so the
            // frame leaves rather than point at the wrong region.
            var rotateView = viewer.querySelector('[data-rotate]');
            if (rotateView) {
                rotateView.addEventListener('click', removePreCaseView);
            }
            preCaseTools.querySelector('[data-precase-crop-start]').addEventListener('click', beginPreCaseCrop);
            preCaseTools.querySelector('[data-precase-crop-apply]').addEventListener('click', function (event) { postPreCaseCrop(false, event.currentTarget); });
            preCaseTools.querySelector('[data-precase-crop-clear]').addEventListener('click', function (event) { postPreCaseCrop(true, event.currentTarget); });
            preCaseTools.querySelector('[data-precase-crop-cancel]').addEventListener('click', endPreCaseCrop);
            preCaseTools.querySelector('[data-precase-tag-select]').addEventListener('change', function (event) {
                postPreCaseTag(event.target.value, true, event.target);
            });
            preCaseTools.addEventListener('click', function (event) {
                var remove = event.target.closest('[data-precase-tag-remove]');
                if (remove) {
                    postPreCaseTag(remove.getAttribute('data-precase-tag-remove'), false, remove);
                }
            });
        }

        var release = null;

        function open(trigger, returnTo) {
            var set = trigger.closest('[data-evidence-set]');
            // Only previewable siblings join the paging set. A document table
            // carries every version, previewable or not; without this filter
            // Next could land on one and set a hidden iframe's src, which
            // downloads it unasked and leaves the loading state stuck on.
            items = (set
                ? Array.prototype.slice.call(set.querySelectorAll('[data-evidence-item]'))
                : [trigger]).filter(function (item) {
                    return previewKind(item.getAttribute('data-media-type')) !== '';
                });
            var start = items.indexOf(trigger);
            invoker = returnTo || trigger;
            viewer.hidden = false;
            release = inertOutside(viewer);
            // Marks the page as the Case viewer does, so a dialog beneath
            // (an e-mail's) leaves Escape and Tab to the viewer.
            document.body.classList.add('has-viewer');
            document.addEventListener('keydown', onKeydown, true);
            show(start < 0 ? 0 : start);
            var controls = focusable();
            if (controls.length > 0) {
                controls[0].focus();
            }
        }

        function close() {
            viewer.hidden = true;
            if (release) {
                release();
                release = null;
            }
            document.body.classList.remove('has-viewer');
            document.removeEventListener('keydown', onKeydown, true);
            // Drop the source so a large preview stops loading once it is off
            // screen; the next open sets it again.
            image.removeAttribute('src');
            frame.removeAttribute('src');
            video.removeAttribute('src');
            video.load();
            stage.classList.remove('rot-90', 'rot-180', 'rot-270');
            settle();
            if (invoker) {
                invoker.focus();
            }
        }

        function step(offset) {
            var target = index + offset;
            if (target >= 0 && target < items.length) {
                show(target);
            }
        }

        function onKeydown(event) {
            if (event.key === 'Escape') {
                // Safe: closing a preview changes nothing.
                event.preventDefault();
                close();
                return;
            }
            if (event.key === 'ArrowLeft') {
                event.preventDefault();
                step(-1);
                return;
            }
            if (event.key === 'ArrowRight') {
                event.preventDefault();
                step(1);
                return;
            }
            if (event.key !== 'Tab') {
                return;
            }
            var controls = focusable();
            if (controls.length === 0) {
                return;
            }
            var first = controls[0];
            var last = controls[controls.length - 1];
            if (event.shiftKey && document.activeElement === first) {
                event.preventDefault();
                last.focus();
            } else if (!event.shiftKey && document.activeElement === last) {
                event.preventDefault();
                first.focus();
            }
        }

        image.addEventListener('load', settle);
        image.addEventListener('error', settle);
        frame.addEventListener('load', settle);
        frame.addEventListener('error', settle);
        video.addEventListener('loadedmetadata', settle);
        video.addEventListener('error', settle);
        previous.addEventListener('click', function () { step(-1); });
        following.addEventListener('click', function () { step(1); });
        viewer.querySelectorAll('[data-evidence-close]').forEach(function (control) {
            control.addEventListener('click', close);
        });
        window.pegasusUi.onBackdropClick(viewer, close);

        // Root-scoped for the same reason as the dialog openers: a Files body
        // mounted as the reader reaches it must open its own viewer.
        function bindEvidenceItems(root) {
            root.querySelectorAll('[data-evidence-item]').forEach(function (trigger) {
                if (trigger.dataset.evidenceItemBound === 'true') {
                    return;
                }
                trigger.dataset.evidenceItemBound = 'true';
                trigger.addEventListener('click', function (event) {
                    if (!previewKind(trigger.getAttribute('data-media-type'))) {
                        return;
                    }
                    event.preventDefault();
                    open(trigger);
                });
            });
        }
        bindEvidenceItems(document);
        (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bindEvidenceItems);

        // A document the browser cannot draw (a Word document) is shown as
        // the PDF rendering its link names. It is fetched first, so a
        // rendering still being made is a wait on the button rather than an
        // error page in the frame, and it opens by itself: a detached link
        // stands in for it, naming the rendering to show and the row's own
        // file to save.
        var heldRendering = '';
        function bindDocumentPreviews(root) {
            root.querySelectorAll('[data-document-preview]').forEach(function (trigger) {
                if (trigger.dataset.documentPreviewBound === 'true') {
                    return;
                }
                trigger.dataset.documentPreviewBound = 'true';
                trigger.addEventListener('click', function (event) {
                    event.preventDefault();
                    if (trigger.hasAttribute('data-busy')) {
                        return;
                    }
                    window.pegasusBusy.start(trigger, null, trigger.getAttribute('data-busy-label'));
                    window.pegasusUi.fetchPreview(trigger.href).then(function (preview) {
                        var item = document.createElement('a');
                        item.setAttribute('href', preview.url);
                        item.setAttribute('data-media-type', 'application/pdf');
                        item.setAttribute('data-file-name', trigger.getAttribute('data-file-name') || preview.name);
                        item.setAttribute('data-download-href', trigger.getAttribute('data-download-href') || preview.url);
                        if (heldRendering) {
                            URL.revokeObjectURL(heldRendering);
                        }
                        heldRendering = preview.url;
                        open(item, trigger);
                    }, function (error) {
                        window.pegasusToast(error.message);
                    }).then(function () {
                        window.pegasusBusy.end(trigger);
                    });
                });
            });
        }
        bindDocumentPreviews(document);
        (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bindDocumentPreviews);
    })();

    (function () {
        'use strict';

        // A gallery tile that fails to load, on every page that draws
        // img[data-gallery-image], the Case page included. The route answers a
        // throttled or in-flight read with 503 and Retry-After: 5, so two retries
        // paced to that advice are usually the whole fix; a successful response is the only
        // cacheable one. Re-setting the same src is not reliably a re-request —
        // some browsers skip the network entirely when the URL is unchanged —
        // so the attribute is removed first to force a fresh fetch, and no
        // cache-busting query is needed. When the retry fails too the tile
        // becomes the same placeholder a not-yet-stored file draws, naming the
        // file rather than showing the browser's broken-image mark.
        function bindGalleryImages(root) {
            root.querySelectorAll('img[data-gallery-image]').forEach(function (image) {
                if (image.dataset.galleryImageBound === 'true') {
                    return;
                }
                image.dataset.galleryImageBound = 'true';
                function handleFailure() {
                    var source = image.getAttribute('src');
                    if (!source) {
                        return;
                    }
                    var retries = Number(image.dataset.galleryRetries || '0');
                    if (retries < 2) {
                        image.dataset.galleryRetries = String(retries + 1);
                        window.setTimeout(function () {
                            image.removeAttribute('src');
                            image.setAttribute('src', source);
                        }, 5000 * (retries + 1));
                        return;
                    }
                    var tile = image.closest('.gallery-item');
                    if (!tile) {
                        return;
                    }
                    image.remove();
                    tile.setAttribute('data-gallery-placeholder', '');
                    var caption = tile.querySelector('.gallery-caption');
                    if (caption && !caption.querySelector('small')) {
                        var note = document.createElement('small');
                        note.textContent = 'Storing…';
                        caption.appendChild(note);
                    }
                }
                image.addEventListener('error', handleFailure);
                // A tile whose image already failed before this end-of-body
                // script ran (a 503 during the initial page load) fired its
                // error event before this listener existed to catch it, and
                // the browser never re-fires a load failure on its own. Catch
                // that already-failed state at bind time and start the same
                // retry pacing immediately instead of leaving the tile stuck.
                if (image.complete && image.naturalWidth === 0 && image.getAttribute('src')) {
                    handleFailure();
                }
            });
        }
        bindGalleryImages(document);
        (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bindGalleryImages);
    })();

    // The case type exists only while a New instruction is selected; the
    // select drives its visibility.
    document.querySelectorAll('[data-work-type-toggle]').forEach(function (select) {
        var scope = select.closest('[data-dialog]') || document;
        function sync() {
            var isInstruction = select.value === 'new-instruction';
            scope.querySelectorAll('[data-work-type-field]').forEach(function (field) {
                field.hidden = !isInstruction;
            });
        }
        select.addEventListener('change', sync);
        sync();
    });

    // Create case: a Triage Case asks only for the Principal and the
    // registration, so choosing it hides every other field and stops it being
    // required; a one-off for a private customer names no Principal, needs no
    // claim number, asks for the claimant's address and is never a Triage.
    // Each field says which of these hides it or makes it
    // optional; what the markup required is remembered once, so the two
    // controls never fight over a field. Without script every field shows and
    // the server takes only what the chosen kind of Case needs.
    document.querySelectorAll('[data-manual-case-type]').forEach(function (select) {
        var form = select.closest('form');
        if (!form) {
            return;
        }
        var triageValue = select.getAttribute('data-manual-case-type');
        var triageOption = select.querySelector('option[value="' + triageValue + '"]');
        var privateCustomer = form.querySelector('[data-manual-private-customer]');
        var fields = form.querySelectorAll(
            '[data-triage-hidden], [data-private-hidden], [data-private-only], [data-private-required]');
        fields.forEach(function (field) {
            field.querySelectorAll('input, select, textarea').forEach(function (control) {
                if (control.required) {
                    control.setAttribute('data-required', '');
                }
            });
        });
        function sync() {
            var isPrivate = !!(privateCustomer && privateCustomer.checked);
            if (triageOption) {
                triageOption.disabled = isPrivate;
                if (isPrivate && select.value === triageValue) {
                    select.value = select.options[0].value;
                }
            }
            var triage = select.value === triageValue;
            fields.forEach(function (field) {
                var hidden = (triage && field.hasAttribute('data-triage-hidden'))
                    || (isPrivate && field.hasAttribute('data-private-hidden'))
                    || (!isPrivate && field.hasAttribute('data-private-only'));
                // A one-off's customer name is asked of a private customer only;
                // a Case for a Principal is created without it.
                var privateRequired = field.hasAttribute('data-private-required');
                field.hidden = hidden;
                field.querySelectorAll('input, select, textarea').forEach(function (control) {
                    control.required = !hidden
                        && (privateRequired ? isPrivate : control.hasAttribute('data-required'));
                });
                if (privateRequired) {
                    field.querySelectorAll('label').forEach(function (label) {
                        label.classList.toggle('req', isPrivate);
                    });
                }
            });
        }
        select.addEventListener('change', sync);
        if (privateCustomer) {
            privateCustomer.addEventListener('change', sync);
        }
        sync();
    });

    // Create case: the Claim Source list follows the typed Principal. The
    // Claim Sources linked to it come first under its code and the others
    // under their own heading, each in name order, as the Case record draws
    // them; a Principal with none linked, and a one-off for a
    // private customer, keep the one plain list. Each option carries the codes
    // it is linked to and its place in name order. Without script the list
    // stays as the server drew it for the code the form opened with.
    document.querySelectorAll('select[data-linked-choices]').forEach(function (select) {
        var form = select.closest('form');
        var principal = form && form.querySelector(select.getAttribute('data-linked-choices'));
        if (!principal) {
            return;
        }
        var othersLabel = select.getAttribute('data-others-label') || '';
        var options = Array.prototype.slice.call(select.querySelectorAll('option[data-principals]'));
        options.sort(function (first, second) {
            return Number(first.getAttribute('data-order')) - Number(second.getAttribute('data-order'));
        });
        function group(label, members) {
            var element = document.createElement('optgroup');
            element.label = label;
            members.forEach(function (option) {
                element.appendChild(option);
            });
            return element;
        }
        function sync() {
            var code = principal.closest('[hidden]') ? '' : principal.value.trim().toUpperCase();
            var chosen = select.value;
            var linked = [];
            var others = [];
            options.forEach(function (option) {
                var codes = (option.getAttribute('data-principals') || '').toUpperCase().split(' ');
                (code && codes.indexOf(code) >= 0 ? linked : others).push(option);
                option.remove();
            });
            select.querySelectorAll('optgroup').forEach(function (element) {
                element.remove();
            });
            if (linked.length === 0) {
                others.forEach(function (option) {
                    select.appendChild(option);
                });
            } else {
                select.appendChild(group(code, linked));
                if (others.length > 0) {
                    select.appendChild(group(othersLabel, others));
                }
            }
            select.value = chosen;
        }
        principal.addEventListener('input', sync);
        form.addEventListener('change', sync);
    });
})();

// --- Inbox ledger ticks and the message record's Type select -----------------
// Select all ticks every row and reveals the bulk bar; the Type select posts
// its correction as it changes (v42 H). Without script the noscript Save
// button posts the same form.
(function () {
    'use strict';
    function bulkBar() {
        var bar = document.getElementById('mail-bulk');
        if (!bar) { return; }
        var ticked = document.querySelectorAll('[data-mail-tick]:checked').length;
        bar.hidden = ticked === 0;
        var count = bar.querySelector('[data-bulk-count]');
        if (count) { count.textContent = String(ticked); }
    }
    document.addEventListener('change', function (event) {
        var target = event.target;
        if (!(target instanceof HTMLInputElement)) { return; }
        if (target.matches('[data-mail-tick-all]')) {
            document.querySelectorAll('[data-mail-tick]').forEach(function (box) {
                if (box instanceof HTMLInputElement) { box.checked = target.checked; }
            });
            target.indeterminate = false;
            bulkBar();
            return;
        }
        if (target.matches('[data-mail-tick]')) {
            var boxes = Array.prototype.slice.call(document.querySelectorAll('[data-mail-tick]'));
            var all = document.querySelector('[data-mail-tick-all]');
            if (all instanceof HTMLInputElement) {
                var checked = boxes.filter(function (box) { return box instanceof HTMLInputElement && box.checked; }).length;
                all.checked = boxes.length > 0 && checked === boxes.length;
                all.indeterminate = checked > 0 && checked < boxes.length;
            }
            bulkBar();
        }
    });
    document.addEventListener('change', function (event) {
        var select = event.target;
        if (!(select instanceof HTMLSelectElement) || !select.matches('[data-mail-type-select]') || !select.form) {
            return;
        }
        if (typeof select.form.requestSubmit === 'function') { select.form.requestSubmit(); }
        else { select.form.submit(); }
    });
})();

// --- The e-mail dialog: one message over its list, and the Inbox's ticks -----
// (v41 I2, I6, I10, I17, I18). Every control is a real link or form:
// without script a subject opens the /Inbox/{id} page and the bulk form posts
// as it is. Wherever a page holds the mount (the Inbox, a Case and a Triage
// Case), a list's subject or Reply opens the message in the dialog the
// record's Dialog handler draws. Previous and Next walk the rendered rows of
// the list the message was opened from (the Inbox's, or the Case's
// Correspondence or Queries), so a press asks the server only for the message
// it opens; a request is never aborted, so a quick walk down the list leaves
// no cancelled requests behind. A write made in the dialog returns to the page
// it was opened on with `open` naming the message, and this reopens it.
(function () {
    'use strict';
    var mount = document.querySelector('[data-mail-dialog-root]');
    if (!mount || typeof window.fetch !== 'function') { return; }
    // The Inbox has its list context and selection mark; a Case page has
    // neither, and its mount names the Case every request carries back.
    var workspace = document.querySelector('[data-mail-workspace]');
    var returnCase = mount.getAttribute('data-mail-return-case') || '';

    var CONTEXT = ['mailbox', 'folder', 'pageNumber', 'search', 'queue', 'sort'];
    // What a landing names for the message it opens, beside `open` itself.
    var LANDING = ['compose', 'mailOperationId', 'correspondenceCaseReference', 'markQueryDone', 'aiJob', 'template'];
    var DIALOG = 'mailMessageDialog';
    var latest = 0;
    var opener = null;
    // The list the open message came from, and its name: a Case section drawn
    // anew replaces the element, and the name finds the new one.
    var list = null;
    var listName = '';

    function listOf(element) { return element ? element.closest('[data-mail-list]') : null; }
    function currentList() {
        if (!list || !list.isConnected) {
            list = listName ? document.querySelector('[data-mail-list="' + listName + '"]') : null;
        }
        return list;
    }
    function rows() {
        var holder = currentList();
        return holder ? Array.prototype.slice.call(holder.querySelectorAll('[data-mail-row]')) : [];
    }
    function rowOf(id) {
        return rows().filter(function (row) { return row.getAttribute('data-mail-row') === id; })[0] || null;
    }
    function isModified(event) { return event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey; }
    function dialogShown() { return mount.querySelector('[data-dialog="' + DIALOG + '"]'); }

    // The Inbox's selection mark: the row carries it and the address names
    // it, so a reload or Back lands on it.
    function pin(row) {
        if (!workspace) { return; }
        rows().forEach(function (candidate) {
            if (candidate === row) {
                candidate.setAttribute('aria-current', 'true');
            } else {
                candidate.removeAttribute('aria-current');
            }
        });
        var address = new URL(window.location.href);
        address.searchParams.set('selected', row.getAttribute('data-mail-row'));
        window.history.replaceState(window.history.state, '', address.toString());
    }

    // A link into the record, as the record's Dialog handler: the same address
    // with the handler, the Inbox's own list context where the link has none,
    // and on a Case page the Case and the list it was opened from.
    function fragmentUrl(href) {
        var url = new URL(href, window.location.href);
        url.searchParams.set('handler', 'Dialog');
        if (workspace) {
            var here = new URLSearchParams(window.location.search);
            CONTEXT.forEach(function (key) {
                if (!url.searchParams.has(key) && here.has(key)) { url.searchParams.set(key, here.get(key)); }
            });
        }
        if (returnCase) {
            url.searchParams.set('returnCase', returnCase);
            url.searchParams.set('returnSection', listName === 'queries' ? 'queries' : 'files');
        }
        return url.toString();
    }

    // Previous and Next are resolved from the rendered rows: disabled at the ends
    // of the list's rows, and for a message that is not among them.
    function walk(dialog) {
        var ids = rows().map(function (row) { return row.getAttribute('data-mail-row'); });
        var at = ids.indexOf(dialog.getAttribute('data-mail-message'));
        var previous = dialog.querySelector('[data-mail-previous]');
        var next = dialog.querySelector('[data-mail-next]');
        if (previous) { previous.disabled = at < 1; }
        if (next) { next.disabled = at < 0 || at >= ids.length - 1; }
    }

    function show(html) {
        var parsed = new DOMParser().parseFromString(html, 'text/html');
        var nodes = Array.prototype.slice.call(parsed.body.children).map(function (node) {
            return document.importNode(node, true);
        });
        // A dialog already open is closed in the shell's own way first, so its
        // inert shell, focus trap and Escape listener do not outlive it.
        var shown = dialogShown();
        if (shown && !shown.hidden && typeof shown.pegasusClose === 'function') { shown.pegasusClose(); }
        mount.replaceChildren.apply(mount, nodes);
        (window.pegasusMountBinders || []).forEach(function (bind) { bind(mount); });
        if (typeof window.pegasusBindCasePickers === 'function') { window.pegasusBindCasePickers(mount); }
        var dialog = dialogShown();
        if (!dialog || typeof dialog.pegasusOpen !== 'function') { return; }
        dialog.pegasusOpen(opener);
        walk(dialog);
        reveal(dialog);
    }

    // The conversation stacks oldest first (v54 D1): the opened message is
    // brought to the top of the scrolling body, at once. A notice or a send's
    // status above the stack is the answer to what staff just did, so the body
    // then stays at its top.
    function reveal(dialog) {
        var opened = dialog.querySelector('[data-mail-opened]');
        var body = opened ? opened.closest('.dialog-body') : null;
        if (!body || body.querySelector('.notice, .panel, .validation-summary-errors')) { return; }
        body.scrollTop += opened.getBoundingClientRect().top - body.getBoundingClientRect().top;
    }

    function load(href) {
        var mine = ++latest;
        window.fetch(fragmentUrl(href), { credentials: 'same-origin', headers: { 'Accept': 'text/html' } })
            .then(function (response) {
                if (!response.ok || response.redirected
                    || !(response.headers.get('Content-Type') || '').includes('text/html')) {
                    throw new Error('message: ' + response.status);
                }
                return response.text();
            })
            .then(function (html) {
                if (mine === latest) { show(html); }
            })
            .catch(function () {
                // The record page is what the link always was; from a Case
                // page it keeps the Case, so its way back returns there.
                if (mine === latest) { window.location.assign(recordUrl(href)); }
            });
    }

    function recordUrl(href) {
        if (!returnCase) { return href; }
        var url = new URL(fragmentUrl(href));
        url.searchParams.delete('handler');
        return url.toString();
    }

    // Opens the message a list's link names, remembering the list and marking
    // the row it belongs to.
    function openLink(link) {
        var holder = listOf(link);
        if (holder) {
            list = holder;
            listName = holder.getAttribute('data-mail-list') || '';
        }
        var row = link.closest('[data-mail-row]');
        if (row) { pin(row); }
        opener = link;
        load(link.href);
    }

    function openRow(row) {
        var link = row ? row.querySelector('a[data-mail-open]') : null;
        if (link) { openLink(link); }
    }

    function step(delta) {
        var dialog = dialogShown();
        if (!dialog) { return; }
        var listed = rows();
        var at = listed.indexOf(rowOf(dialog.getAttribute('data-mail-message')));
        if (at >= 0 && listed[at + delta]) { openRow(listed[at + delta]); }
    }

    // On the document, so a Case section drawn anew needs no binding of its
    // own, and in the capture phase, so the opener is taken before a link's
    // busy state or a Case's way-out handling reads the click as a navigation.
    document.addEventListener('click', function (event) {
        var target = event.target instanceof Element ? event.target : null;
        if (!target) { return; }
        var link = target.closest('a[data-mail-open]');
        if (link && listOf(link) && !isModified(event)) {
            event.preventDefault();
            openLink(link);
            return;
        }
        // Send chaser opens its composer in this same dialogue; the
        // link stays the composer's page for a new tab and without script.
        var composer = target.closest('a[data-mail-compose-open]');
        if (composer && !isModified(event)) {
            event.preventDefault();
            opener = composer;
            load(composer.href);
            return;
        }
        // On the Inbox a click on the row anywhere but a link, a button, a form
        // or the tick pins it.
        var clicked = workspace ? target.closest('[data-mail-row]') : null;
        if (clicked && workspace.contains(clicked)
            && !target.closest('a, button, form, label, input, select, textarea')) {
            pin(clicked);
        }
    }, true);

    mount.addEventListener('click', function (event) {
        var target = event.target instanceof Element ? event.target : null;
        var control = target
            ? target.closest('[data-mail-previous], [data-mail-next], a[data-mail-dialog-link]')
            : null;
        if (!control) { return; }
        if (control.hasAttribute('data-mail-previous') || control.hasAttribute('data-mail-next')) {
            event.preventDefault();
            step(control.hasAttribute('data-mail-next') ? 1 : -1);
            return;
        }
        // A modified click is a new tab onto the record page, as the link always was.
        if (isModified(event)) { return; }
        event.preventDefault();
        load(control.href);
    });

    // Dismiss in the dialog moves on: the message the list reads after this one,
    // else the one before it, else the list (v41 I10).
    mount.addEventListener('submit', function (event) {
        var form = event.target;
        if (!(form instanceof HTMLFormElement) || !form.hasAttribute('data-message-dismissal')) { return; }
        var field = form.querySelector('[data-mail-next-id]');
        var dialog = form.closest('[data-dialog]');
        if (!field || !dialog) { return; }
        var listed = rows();
        var at = listed.indexOf(rowOf(dialog.getAttribute('data-mail-message')));
        var following = at >= 0 ? (listed[at + 1] || listed[at - 1]) : null;
        field.value = following ? following.getAttribute('data-mail-row') : '';
    }, true);

    // The opened message's view as sent takes its height once it has loaded,
    // so the opened message is brought to the top of the body again then.
    mount.addEventListener('pegasus:mail-sent-shown', function (event) {
        var target = event.target instanceof Element ? event.target : null;
        var dialog = dialogShown();
        if (dialog && !dialog.hidden && target && target.closest('[data-mail-opened]')) { reveal(dialog); }
    });

    if (workspace) {
        // The ticked count is the bare number; Correct classification opens its
        // dialog only while something is ticked (a post with nothing ticked writes nothing).
        var count = workspace.querySelector('[data-bulk-count]');
        var ticks = function () { return workspace.querySelectorAll('input[data-mail-tick]:checked').length; };
        if (count) {
            count.textContent = String(ticks());
            workspace.addEventListener('change', function (event) {
                if (event.target instanceof Element && event.target.matches('input[data-mail-tick]')) {
                    count.textContent = String(ticks());
                }
            });
        }
        document.addEventListener('click', function (event) {
            var button = event.target instanceof Element ? event.target.closest('[data-bulk-classify]') : null;
            if (button && ticks() === 0) {
                event.preventDefault();
                event.stopImmediatePropagation();
            }
        }, true);
    }

    // A write made in the dialog lands here with `open` naming its message,
    // and on a Case page `section` naming the list it was opened from. The
    // landing's own parameters ride to the record once and leave the address.
    var address = new URL(window.location.href);
    var opening = address.searchParams.get('open');
    // A composer that answers no message reopens the same way: the landing
    // names it in `compose` and no message, and the mount names the address
    // that draws it for its Case: the rejection's new message (`compose=new`)
    // or Send chaser (`compose=chaser`).
    var COMPOSERS = { 'new': 'data-mail-new-message', 'chaser': 'data-mail-chaser' };
    var composing = address.searchParams.get('compose');
    var fresh = !opening && Object.prototype.hasOwnProperty.call(COMPOSERS, composing)
        ? mount.getAttribute(COMPOSERS[composing])
        : null;
    if (fresh) {
        var composer = new URL(fresh, window.location.href);
        LANDING.forEach(function (key) {
            if (key !== 'compose' && address.searchParams.has(key)) {
                composer.searchParams.set(key, address.searchParams.get(key));
            }
            address.searchParams.delete(key);
        });
        window.history.replaceState(window.history.state, '', address.toString());
        listName = address.searchParams.get('section') === 'queries' ? 'queries' : 'files';
        load(composer.toString());
    }
    if (opening) {
        var url = new URL('/Inbox/' + encodeURIComponent(opening), window.location.href);
        LANDING.forEach(function (key) {
            if (address.searchParams.has(key)) { url.searchParams.set(key, address.searchParams.get(key)); }
            address.searchParams.delete(key);
        });
        address.searchParams.delete('open');
        window.history.replaceState(window.history.state, '', address.toString());
        listName = workspace
            ? (workspace.getAttribute('data-mail-list') || '')
            : address.searchParams.get('section') === 'queries' ? 'queries' : 'files';
        var openedRow = rowOf(opening);
        var openedLink = openedRow ? openedRow.querySelector('a[data-mail-open]') : null;
        if (openedRow) { pin(openedRow); }
        opener = openedLink;
        if (openedLink) {
            // The row's own link carries the Inbox's list context.
            var linked = new URL(openedLink.href, window.location.href);
            url.searchParams.forEach(function (value, key) { linked.searchParams.set(key, value); });
            url = linked;
        }
        load(url.toString());
    }
})();

// --- An e-mail as sent (v54 D5 to D8) ---------------------------
// A message whose original has formatting opens as it was sent: the record
// draws its plain text and an empty holder naming the view's address, and
// this frames the view there once the message is unfolded, in the dialog and
// on the /Inbox/{id} page alike. The frame runs no script; its document is
// read from here (same origin, sandboxed) to size the frame to it and to tell
// a view from the empty answer of a message with no formatting. Until the
// view has shown, the switch stays hidden; where it cannot show (no
// formatting, the original unreadable, an error, or nothing in 15 seconds)
// the plain text stays and there is no switch. Without script the plain text
// is all there is.
(function () {
    'use strict';
    var WAIT_MS = 15000;

    function documentOf(frame) {
        try { return frame.contentDocument; } catch (error) { return null; }
    }
    function isBlank(doc) { return !!doc && doc.URL === 'about:blank'; }
    // A view is the rendered document, whose links open a new tab; the empty
    // answer, a status page or a sign-in page is not.
    function isView(doc) {
        return !!doc && !isBlank(doc) && !!doc.documentElement
            && doc.documentElement.getAttribute('data-mail-as-sent') !== 'none'
            && !!doc.querySelector('base[target="_blank"]');
    }

    // The frame is as tall as its document, so only the dialog's body scrolls.
    // A document that overflows its frame is measured by its scroll height,
    // one that fits by its own box; a wide one's scroll bar is added.
    function fit(frame) {
        var doc = documentOf(frame);
        var root = doc ? doc.documentElement : null;
        var view = frame.contentWindow;
        if (!root || !view || frame.getClientRects().length === 0) { return; }
        var height = root.scrollHeight > root.clientHeight
            ? root.scrollHeight
            : Math.ceil(root.getBoundingClientRect().height);
        var next = Math.max(1, height + Math.max(0, view.innerHeight - root.clientHeight)) + 'px';
        if (frame.style.height !== next) { frame.style.height = next; }
    }

    // Pictures still arriving, and a change of width, size the frame again.
    function watch(frame, doc) {
        var refit = function () { fit(frame); };
        Array.prototype.forEach.call(doc.images, function (image) {
            if (!image.complete) {
                image.addEventListener('load', refit);
                image.addEventListener('error', refit);
            }
        });
        if (typeof window.ResizeObserver === 'function') {
            var width = -1;
            new window.ResizeObserver(function () {
                if (frame.clientWidth === width) { return; }
                width = frame.clientWidth;
                refit();
            }).observe(frame);
        }
        window.requestAnimationFrame(refit);
    }

    function start(holder) {
        var message = holder.closest('[data-mail-msg]');
        var text = message ? message.querySelector('[data-mail-text]') : null;
        var button = message ? message.querySelector('[data-mail-format]') : null;
        var src = holder.getAttribute('data-mail-sent-src');
        if (!text || !src) { return; }

        var frame = document.createElement('iframe');
        frame.className = 'mail-sent-frame';
        frame.setAttribute('sandbox', 'allow-same-origin allow-popups allow-popups-to-escape-sandbox');
        frame.setAttribute('referrerpolicy', 'no-referrer');
        frame.title = holder.getAttribute('data-mail-sent-title') || '';
        var state = 'waiting';
        var timer = 0;

        function none() {
            if (state !== 'waiting') { return; }
            state = 'none';
            window.clearTimeout(timer);
            frame.remove();
            holder.removeAttribute('aria-busy');
            holder.hidden = true;
            text.hidden = false;
        }

        function shown(doc) {
            state = 'shown';
            window.clearTimeout(timer);
            holder.removeAttribute('aria-busy');
            fit(frame);
            watch(frame, doc);
            if (button) {
                button.hidden = false;
                button.addEventListener('click', function () {
                    // Pressed while plain text shows; the title names the view a press shows.
                    var plain = button.getAttribute('aria-pressed') !== 'true';
                    holder.hidden = plain;
                    text.hidden = !plain;
                    button.setAttribute('aria-pressed', String(plain));
                    button.title = (plain
                        ? button.getAttribute('data-mail-format-as-sent')
                        : button.getAttribute('data-mail-format-plain')) || '';
                    if (!plain) { fit(frame); }
                });
            }
            holder.dispatchEvent(new CustomEvent('pegasus:mail-sent-shown', { bubbles: true }));
        }

        frame.addEventListener('load', function () {
            var doc = documentOf(frame);
            if (state === 'shown') { fit(frame); return; }
            if (state !== 'waiting' || isBlank(doc)) { return; }
            if (isView(doc)) { shown(doc); } else { none(); }
        });
        frame.addEventListener('error', none);
        // A view whose document has arrived shows while its pictures still
        // load; anything else by then is the plain text.
        timer = window.setTimeout(function () {
            var doc = documentOf(frame);
            if (state === 'waiting' && isView(doc) && doc.readyState !== 'loading') { shown(doc); } else { none(); }
        }, WAIT_MS);

        // The view waits with the viewer's spinner in place of the plain text.
        holder.setAttribute('aria-busy', 'true');
        frame.src = src;
        holder.appendChild(frame);
        holder.hidden = false;
        text.hidden = true;
    }

    function bindAsSent(root) {
        root.querySelectorAll('[data-mail-sent]').forEach(function (holder) {
            if (holder.dataset.mailSentBound === 'true') { return; }
            holder.dataset.mailSentBound = 'true';
            var details = holder.closest('details');
            if (!details || details.open) {
                start(holder);
                return;
            }
            // A folded message frames its view the first time it is unfolded.
            details.addEventListener('toggle', function opened() {
                if (!details.open) { return; }
                details.removeEventListener('toggle', opened);
                start(holder);
            });
        });
    }
    bindAsSent(document);
    (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bindAsSent);
})();

// ===========================================================================
// Integrated Operations Workspace shell modules. Each section is
// self-contained and progressive: without script the markup it enhances is a
// working link, form or list. New sections go below; nothing above is
// reordered.
// ===========================================================================

// --- Toasts ----------------------------------------------------------------
// A transient status line in the fixed [data-toast-region]. A page-rendered
// confirmation ([data-confirmation]) is also announced this way so an action
// taken elsewhere is noticed without hunting for the notice.
(function () {
    'use strict';
    var region = document.querySelector('[data-toast-region]');
    if (!region) {
        return;
    }

    // Every toast can be put away before it goes: the shared dismiss
    // control, removed by the [data-dismiss] handler.
    function dismissable(element) {
        element.setAttribute('data-dismissable', '');
        var close = document.createElement('button');
        close.type = 'button';
        close.className = 'dismiss';
        close.setAttribute('data-dismiss', '');
        close.setAttribute('aria-label', 'Dismiss');
        close.appendChild(window.pegasusUi.glyph('icon-x', 'icon'));
        element.appendChild(close);
    }

    function toast(title, tone) {
        var element = document.createElement('div');
        element.className = 'toast' + (tone ? ' toast--' + tone : '');
        element.setAttribute('role', 'status');
        var strong = document.createElement('strong');
        strong.textContent = title;
        element.appendChild(strong);
        dismissable(element);
        region.appendChild(element);
        window.setTimeout(function () { element.remove(); }, 4200);
    }

    window.pegasusToast = toast;

    var confirmation = document.querySelector('[data-confirmation]');
    if (confirmation) {
        toast(confirmation.textContent.trim());
    }
})();

// --- Undo toast ---------------------------------------------------------------
// The one Undo a removal offers for eight seconds: a Repair Spec line (v28 P16)
// and an unpinned note (v60). restore is told whether Undo was pressed from the
// keyboard. A toast asked to wait is not taken away while it holds the focus or
// the pointer. Returns the Undo button, or null with no toast region.
(function () {
    'use strict';
    window.pegasusUndoToast = function (text, label, restore, options) {
        var region = document.querySelector('[data-toast-region]');
        if (!region) {
            return null;
        }
        var note = document.createElement('div');
        note.className = 'toast toast--undo';
        note.setAttribute('role', 'status');
        var strong = document.createElement('strong');
        strong.textContent = text;
        var undo = document.createElement('button');
        undo.type = 'button';
        undo.className = 'btn btn--small';
        undo.textContent = label;
        undo.addEventListener('click', function (event) { restore(event.detail === 0); note.remove(); });
        note.appendChild(strong);
        note.appendChild(undo);
        region.appendChild(note);
        function expire() {
            if (options && options.waitsWhileHeld && (note.contains(document.activeElement) || note.matches(':hover'))) {
                window.setTimeout(expire, 1000);
                return;
            }
            note.remove();
        }
        window.setTimeout(expire, 8000);
        return undo;
    };
})();

// --- Delete case correspondence ----------------------------------------------
// The tick returns to the way the server drew it each time its form opens, a
// refused send's redisplay included: ticked on Send report, unticked on the
// reply composers. A dialog closed without sending keeps its fields while the
// page lives, and the Send report dialog is carried across the Case page's
// in-place updates, so a tick changed on one would ride a later send.
(function () {
    'use strict';
    document.addEventListener('pegasus:dialog-open', function (event) {
        var dialog = event.target;
        if (!(dialog instanceof Element)) { return; }
        dialog.querySelectorAll('[data-delete-case-correspondence]').forEach(function (tick) {
            tick.checked = tick.defaultChecked;
        });
    });
})();

// --- The send-e-mail dialogue's To and Cc boxes -------------------------------
// Every staff send's composer (the Send report composer's, v48 item O): Add To
// recipient and Add Cc recipient add a box with its ×, every box can be removed,
// and the one remaining To box keeps none, since a send needs a To. The boxes
// arrive from the server with their × already drawn; the stack decides which ×
// show. Bound per root, so a composer fetched into a dialogue (the e-mail
// dialogue, a photo link's) works as one drawn with its page.
(function () {
    'use strict';
    function refreshRemovals(stack) {
        if (!stack) { return; }
        var boxes = stack.querySelectorAll('.recip-box');
        var keepOne = stack.hasAttribute('data-mail-recipients-keep-one');
        boxes.forEach(function (box) {
            var remove = box.querySelector('[data-remove-mail-recipient]');
            if (remove) { remove.hidden = keepOne && boxes.length === 1; }
        });
    }
    function bindMailRecipients(root) {
        if (!root || typeof root.querySelectorAll !== 'function') { return; }
        root.querySelectorAll('[data-add-mail-recipient]').forEach(function (button) {
            if (button.dataset.recipientBound) { return; }
            button.dataset.recipientBound = 'true';
            button.addEventListener('click', function () {
                var target = document.getElementById(button.dataset.addMailRecipient);
                if (!target) { return; }
                var model = target.querySelector('.recip-box');
                var input = document.createElement('input');
                input.name = button.dataset.mailRecipientName;
                input.type = 'email';
                input.autocomplete = 'email';
                var first = model ? model.querySelector('input') : null;
                var book = first ? first.getAttribute('list') : null;
                if (book) { input.setAttribute('list', book); }
                input.setAttribute('aria-label', button.dataset.mailRecipientLabel || input.name);
                if (model) {
                    var box = model.cloneNode(true);
                    box.querySelector('input').replaceWith(input);
                    target.appendChild(box);
                } else {
                    target.appendChild(input);
                }
                refreshRemovals(target);
                input.focus();
            });
        });
        root.querySelectorAll('[data-mail-recipients]').forEach(function (stack) {
            if (stack.dataset.recipientsBound) { return; }
            stack.dataset.recipientsBound = 'true';
            stack.addEventListener('click', function (event) {
                var remove = event.target.closest('[data-remove-mail-recipient]');
                if (!remove || !stack.contains(remove)) { return; }
                var box = remove.closest('.recip-box');
                var neighbour = box && (box.nextElementSibling || box.previousElementSibling);
                if (box) { box.remove(); }
                refreshRemovals(stack);
                var focus = neighbour && neighbour.querySelector('input');
                if (focus) { focus.focus(); }
            });
            refreshRemovals(stack);
        });
    }
    bindMailRecipients(document);
    (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bindMailRecipients);
})();

// --- Close case: the rejection's e-mail tick ----------------------------------
// E-mail the Principal is offered only while the outcome it names is chosen:
// each open of the dialog and each change of Outcome shows or hides it, and
// hiding unticks it. Without script it stays in view, and the handler ignores it
// for any other outcome. Ticked, the close is a plain post and not one the Case
// page answers in place (case-workspace.js): the page it lands on opens the:
// e-mail dialogue as it loads, which a page updated in place never does.
(function () {
    'use strict';
    function syncWithin(root) {
        root.querySelectorAll('[data-close-email-principal]').forEach(function (holder) {
            var form = holder.closest('form');
            var outcome = form ? form.querySelector('select[name="outcome"]') : null;
            var tick = holder.querySelector('input[type="checkbox"]');
            if (!outcome || !tick) { return; }
            var offered = outcome.value === holder.getAttribute('data-close-email-principal');
            holder.hidden = !offered;
            if (!offered) { tick.checked = false; }
            form.toggleAttribute('data-no-inplace', tick.checked);
        });
    }
    document.addEventListener('pegasus:dialog-open', function (event) {
        if (event.target instanceof Element) { syncWithin(event.target); }
    });
    document.addEventListener('change', function (event) {
        var control = event.target;
        var changed = (control instanceof HTMLSelectElement && control.name === 'outcome')
            || (control instanceof HTMLInputElement && control.name === 'emailPrincipal');
        if (changed && control.form) { syncWithin(control.form); }
    });
})();

// --- The bell's list ---------------------------------------------------------
// The page carries only the unread count; the Notifications dialog fetches its
// list from /Notifications?handler=List each time it opens, so a page pays for
// the list only when the bell is used. A page opened with ?notifications=1
// draws the list itself, and its dialog opens on load before this listener
// exists, so that first open fetches nothing. A failure says so in the
// dialog's own words (data-notifications-failed) and the next open asks again.
(function () {
    'use strict';
    var latest = 0;
    document.addEventListener('pegasus:dialog-open', function (event) {
        var dialog = event.target;
        if (!(dialog instanceof Element) || !dialog.matches('[data-dialog="notifications-dialog"]')) { return; }
        var body = dialog.querySelector('[data-notifications-body]');
        var url = dialog.getAttribute('data-notifications-url');
        if (!body || !url) { return; }
        var mine = ++latest;
        body.setAttribute('aria-busy', 'true');
        var returnUrl = window.location.pathname + window.location.search;
        fetch(url + '&returnUrl=' + encodeURIComponent(returnUrl), {
            credentials: 'same-origin',
            cache: 'no-store',
            headers: { 'Accept': 'text/html' }
        })
            .then(function (response) {
                if (!response.ok || response.redirected || !(response.headers.get('Content-Type') || '').includes('text/html')) {
                    throw new Error('notifications: ' + response.status);
                }
                return response.text();
            })
            .then(function (html) {
                if (mine !== latest) { return; }
                var parsed = new DOMParser().parseFromString(html, 'text/html');
                body.replaceChildren.apply(body, Array.prototype.map.call(parsed.body.children, function (node) {
                    return document.importNode(node, true);
                }));
                body.removeAttribute('aria-busy');
                (window.pegasusMountBinders || []).forEach(function (bind) { bind(body); });
            })
            .catch(function () {
                if (mine !== latest) { return; }
                var status = document.createElement('p');
                status.className = 'empty-state';
                status.setAttribute('role', 'status');
                status.textContent = dialog.getAttribute('data-notifications-failed') || '';
                body.replaceChildren(status);
                body.removeAttribute('aria-busy');
            });
    });
})();

// --- Command palette --------------------------------------------------------
// The command dialog is pre-rendered with one [data-route] result per route
// the operator may reach plus a "Search Cases for ..." fallback. Typing
// filters by text; ArrowUp/Down move the selection; Enter follows it. Ctrl K
// anywhere, or Enter in the utility bar's [data-command-input], opens it.
(function () {
    'use strict';
    var dialog = document.querySelector('[data-dialog="command-dialog"]');
    if (!dialog) {
        return;
    }
    var globalInput = document.querySelector('[data-command-input]');
    // The palette's content arrives the first time it opens (data-dialog-fragment),
    // so its parts are found and wired then.
    var input = null;
    var results = [];
    var fallback = null;
    var fallbackTerm = null;
    var ready = false;

    var index = 0;

    function visible() {
        return results.filter(function (result) { return !result.hidden; });
    }

    function select(at) {
        var items = visible();
        if (items.length === 0) {
            return;
        }
        index = (at + items.length) % items.length;
        items.forEach(function (item, position) {
            item.setAttribute('aria-selected', position === index ? 'true' : 'false');
        });
        if (!dialog.hidden) {
            items[index].scrollIntoView({ block: 'nearest' });
        }
    }

    function filter() {
        var term = input.value.trim().toLowerCase();
        results.forEach(function (result) {
            if (result === fallback) {
                return;
            }
            result.hidden = term !== '' && result.textContent.toLowerCase().indexOf(term) < 0;
        });
        if (fallback) {
            fallback.hidden = term === '';
            if (fallbackTerm) {
                fallbackTerm.textContent = input.value.trim();
            }
        }
        select(0);
    }

    function searchUrl() {
        return '/Search?query=' + encodeURIComponent(input.value.trim());
    }

    function go(result) {
        window.location.assign(result === fallback ? searchUrl() : (result.getAttribute('data-route') || '/'));
    }

    function open(seed, opener) {
        // Open through the shell's own dialog binding so focus, inert and
        // Escape behave exactly as for every other dialog. The invoker the
        // dialog records for focus-return is the element that actually asked
        // for the palette (the search box on Enter, whatever had focus on
        // Ctrl+K).
        var source = opener || document.activeElement;
        var loaded = dialog.pegasusLoad ? dialog.pegasusLoad() : Promise.resolve();
        loaded.then(function () {
            if (!wire()) {
                return;
            }
            if (!dialog.hidden) {
                input.value = seed || '';
                filter();
                input.focus();
                return;
            }
            if (dialog.pegasusOpen) {
                dialog.pegasusOpen(source);
            }
            input.value = seed || '';
            filter();
            input.focus();
        }, function () { /* the next open asks again */ });
    }

    window.pegasusOpenCommandPalette = open;

    if (globalInput) {
        globalInput.addEventListener('keydown', function (event) {
            if (event.key === 'Enter') {
                event.preventDefault();
                open(globalInput.value, globalInput);
            }
        });
    }

    // Finds the loaded palette's parts and wires them once.
    function wire() {
        if (ready) {
            return true;
        }
        input = dialog.querySelector('[data-command-palette-input]');
        results = Array.prototype.slice.call(dialog.querySelectorAll('.command-result'));
        fallback = dialog.querySelector('[data-command-fallback]');
        fallbackTerm = dialog.querySelector('[data-command-fallback-term]');
        if (!input || results.length === 0) {
            return false;
        }
        ready = true;
        bindPalette();
        filter();
        return true;
    }

    function bindPalette() {
        input.addEventListener('input', filter);
        input.addEventListener('keydown', function (event) {
            if (event.key === 'ArrowDown') {
                event.preventDefault();
                select(index + 1);
            } else if (event.key === 'ArrowUp') {
                event.preventDefault();
                select(index - 1);
            } else if (event.key === 'Enter') {
                event.preventDefault();
                var items = visible();
                if (items[index]) {
                    go(items[index]);
                } else {
                    window.location.assign(searchUrl());
                }
            }
        });
        results.forEach(function (result) {
            result.addEventListener('click', function () { go(result); });
        });
    }
})();

// --- Layout preference cookies (Phase 5b) ------------------------------------
// The server paints the rail width and folded panels
// from first-party cookies, so nothing flashes open before this script runs
// (the CSP allows no inline script). This is the one writer of those cookies:
// Path=/, SameSite=Lax, Secure over HTTPS, readable by script by design; the
// server allow-lists every value it reads (ShellPreferences).
window.pegasusPreferences = (function () {
    'use strict';
    function read(name) {
        var prefix = name + '=';
        var parts = document.cookie ? document.cookie.split('; ') : [];
        for (var i = 0; i < parts.length; i++) {
            if (parts[i].indexOf(prefix) === 0) {
                return parts[i].substring(prefix.length);
            }
        }
        return null;
    }
    // A missing max-age writes a session cookie.
    function write(name, value, maxAgeSeconds) {
        var cookie = name + '=' + value + '; Path=/; SameSite=Lax';
        if (maxAgeSeconds) {
            cookie += '; Max-Age=' + maxAgeSeconds;
        }
        if (window.location.protocol === 'https:') {
            cookie += '; Secure';
        }
        document.cookie = cookie;
    }
    return { read: read, write: write, year: 31536000 };
})();

// --- Rail collapse (v25 C3) ----------------------------------------------------
// The Collapse control at the rail's foot narrows it to icons;
// the choice is per browser in the "pegasus-rail" cookie, which the server
// reads for its first paint. A collapsed link carries its label as a title
// so the name is still readable.
(function () {
    'use strict';
    var shell = document.querySelector('[data-app-shell]');
    var toggle = document.querySelector('[data-rail-toggle]');
    if (!shell || !toggle) {
        return;
    }
    var prefs = window.pegasusPreferences;
    var COOKIE = 'pegasus-rail';
    var links = Array.prototype.slice.call(shell.querySelectorAll('.primary-nav .nav-link'));
    var collapseLabel = toggle.getAttribute('data-label-collapse') || 'Collapse navigation';
    var expandLabel = toggle.getAttribute('data-label-expand') || 'Expand navigation';

    function stored() {
        var value = prefs.read(COOKIE);
        if (value === 'collapsed' || value === 'expanded') {
            return value === 'collapsed';
        }
        prefs.write(COOKIE, 'expanded', prefs.year);
        return false;
    }

    function apply(collapsed) {
        shell.classList.toggle('rail-collapsed', collapsed);
        toggle.setAttribute('aria-expanded', String(!collapsed));
        toggle.setAttribute('aria-label', collapsed ? expandLabel : collapseLabel);
        toggle.title = collapsed ? expandLabel : '';
        links.forEach(function (link) {
            var name = link.querySelector('span');
            if (collapsed && name) {
                link.title = name.textContent.trim();
            } else {
                link.removeAttribute('title');
            }
        });
    }

    var collapsed = stored();
    apply(collapsed);
    toggle.addEventListener('click', function () {
        collapsed = !collapsed;
        apply(collapsed);
        prefs.write(COOKIE, collapsed ? 'collapsed' : 'expanded', prefs.year);
    });
})();

// --- Menus, dismissable notices, collapsible panels ----------------------------
// Frame helpers every page composes (v26 frame rules). Each works on data
// attributes so the markup stays a plain <details>, <button> or <section>:
//   details[data-menu]       one open at a time; Escape or an outside click closes
//   [data-dismiss]           removes the enclosing .notice (or [data-dismissable])
//   [data-collapse="key"]    a panel whose [data-collapse-toggle] folds its body,
//                            remembered in the "pegasus-collapsed" cookie (the
//                            folded keys joined by "|", served in the first paint);
//                            with [data-collapse-folded] the panel starts folded
//                            and the cookie names it once opened
(function () {
    'use strict';

    function openMenus() {
        return Array.prototype.slice.call(document.querySelectorAll('details[data-menu][open]'));
    }

    document.addEventListener('toggle', function (event) {
        var menu = event.target;
        if (!menu || !menu.matches || !menu.matches('details[data-menu]') || !menu.open) {
            return;
        }
        openMenus().forEach(function (other) {
            if (other !== menu && !other.contains(menu)) {
                other.open = false;
            }
        });
    }, true);

    document.addEventListener('click', function (event) {
        // An item that opens a dialog closes its own menu too, so the menu never
        // stands open behind the dialog's backdrop (v36 item V, 9 October 2026).
        var opensDialog = event.target.closest && event.target.closest('[data-dialog-open]');
        openMenus().forEach(function (menu) {
            if (!menu.contains(event.target) || opensDialog) {
                menu.open = false;
            }
        });
    });

    document.addEventListener('keydown', function (event) {
        if (event.key !== 'Escape') {
            return;
        }
        var open = openMenus();
        if (open.length === 0) {
            return;
        }
        open.forEach(function (menu) {
            menu.open = false;
            var summary = menu.querySelector('summary');
            if (summary && menu.contains(document.activeElement)) {
                summary.focus();
            }
        });
    });

    document.addEventListener('click', function (event) {
        var control = event.target.closest('[data-dismiss]');
        if (!control) {
            return;
        }
        var host = control.closest('[data-dismissable], .notice');
        if (host) {
            host.remove();
        }
    });

    var prefs = window.pegasusPreferences;
    var COLLAPSED_COOKIE = 'pegasus-collapsed';
    var KEY_PATTERN = /^[a-z0-9.-]{1,40}$/;
    var MAX_KEYS = 40;

    function saveCollapsedKeys(keys) {
        prefs.write(COLLAPSED_COOKIE, keys.slice(-MAX_KEYS).join('|'), prefs.year);
    }

    function collapsedKeys() {
        var value = prefs.read(COLLAPSED_COOKIE);
        if (value !== null) {
            return value.split('|').filter(function (key) { return KEY_PATTERN.test(key); }).slice(0, MAX_KEYS);
        }
        saveCollapsedKeys([]);
        return [];
    }

    function bindCollapsible(root) {
        root.querySelectorAll('[data-collapse]').forEach(function (panel) {
            if (panel.dataset.collapseBound === 'true') {
                return;
            }
            var toggle = panel.querySelector('[data-collapse-toggle]');
            if (!toggle) {
                return;
            }
            panel.dataset.collapseBound = 'true';
            var key = panel.getAttribute('data-collapse');
            var collapseLabel = toggle.getAttribute('data-label-collapse') || toggle.getAttribute('aria-label') || 'Collapse section';
            var expandLabel = toggle.getAttribute('data-label-expand') || 'Expand section';

            function apply(collapsed) {
                panel.classList.toggle('is-collapsed', collapsed);
                toggle.setAttribute('aria-expanded', String(!collapsed));
                toggle.setAttribute('aria-label', collapsed ? expandLabel : collapseLabel);
            }

            // The server already painted a folded panel from the cookie; the
            // cookie is read again for a body mounted after load. The cookie
            // names a panel that is not as it starts: folded, or opened when
            // it starts folded.
            var foldedFirst = panel.hasAttribute('data-collapse-folded');
            var named = collapsedKeys().indexOf(key) !== -1;
            var collapsed = foldedFirst ? !named : panel.classList.contains('is-collapsed') || named;
            apply(collapsed);
            toggle.addEventListener('click', function () {
                collapsed = !collapsed;
                apply(collapsed);
                var keys = collapsedKeys().filter(function (other) { return other !== key; });
                if (collapsed !== foldedFirst && KEY_PATTERN.test(key)) {
                    keys.push(key);
                }
                saveCollapsedKeys(keys);
            });
        });
    }
    bindCollapsible(document);
    (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bindCollapsible);
})();

// --- Keyboard shortcuts ----------------------------------------------------
// Ctrl K palette, Ctrl U upload, Ctrl N new case, Ctrl S submits the page's
// [data-edit-save] form when one exists, F5 submits [data-refresh-form] so a
// refresh re-queries rather than reloads. Inside an input only Ctrl K acts.
(function () {
    'use strict';
    document.addEventListener('keydown', function (event) {
        var target = event.target;
        var inField = target && target.closest && target.closest('input, select, textarea, [contenteditable="true"]');
        var control = event.ctrlKey || event.metaKey;
        var key = typeof event.key === 'string' ? event.key.toLowerCase() : '';

        if (control && key === 'k') {
            event.preventDefault();
            if (window.pegasusOpenCommandPalette) {
                window.pegasusOpenCommandPalette('', target);
            }
            return;
        }
        if (inField) {
            return;
        }
        if (control && key === 'u' && document.querySelector('.app-rail a[href="/Upload"]')) {
            event.preventDefault();
            window.location.assign('/Upload');
        } else if (control && key === 'n') {
            event.preventDefault();
            window.location.assign('/Cases/Create');
        } else if (control && key === 's') {
            var save = document.querySelector('[data-edit-save]');
            if (save) {
                event.preventDefault();
                var saveForm = save.tagName === 'FORM' ? save : save.closest('form');
                saveForm.requestSubmit();
            }
        } else if (event.key === 'F5' && !control) {
            var refresh = document.querySelector('[data-refresh-form]');
            if (refresh) {
                event.preventDefault();
                refresh.requestSubmit();
            }
        }
    });
})();

// --- Row lists: ArrowUp/Down roving focus -------------------------------------
(function () {
    'use strict';
    var ROW = '.row-button, .scope-button, .inbox-ledger-row, tr[data-select-href], tr[data-cases-row]';
    // By root, so the bell's list, fetched when the dialog opens, roves too.
    function bindRowLists(root) {
        root.querySelectorAll('[data-row-list]').forEach(function (list) {
            if (list.dataset.rowListBound === 'true') {
                return;
            }
            list.dataset.rowListBound = 'true';
            list.addEventListener('keydown', function (event) {
                if (event.key !== 'ArrowDown' && event.key !== 'ArrowUp') {
                    return;
                }
                var rows = Array.prototype.filter.call(
                    list.querySelectorAll(ROW),
                    function (row) { return !row.hidden; });
                if (rows.length === 0) {
                    return;
                }
                var at = rows.indexOf(document.activeElement.closest(ROW));
                event.preventDefault();
                var next = event.key === 'ArrowDown' ? Math.min(at + 1, rows.length - 1) : Math.max(at - 1, 0);
                var row = rows[next];
                if (row.tagName === 'TR' && !row.hasAttribute('tabindex')) {
                    row.setAttribute('tabindex', '-1');
                }
                // A row that is a container rather than a control (the Inbox's
                // rows) hands focus to its first link, which is what Enter opens.
                if (row.tagName === 'DIV') {
                    row = row.querySelector('a[href]') || row;
                }
                row.focus();
            });
        });
    }
    bindRowLists(document);
    (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bindRowLists);
})();

// --- Report period ------------------------------------------------------------
// Typing a From or To makes the period Custom, so Apply keeps the dates typed
// rather than the preset's (Management Reports, item H).
(function () {
    'use strict';
    document.querySelectorAll('[data-period-custom]').forEach(function (input) {
        input.addEventListener('input', function () {
            var preset = input.form && input.form.querySelector('[data-period-preset]');
            if (preset) {
                preset.value = 'custom';
            }
        });
    });
})();

// --- Row-selection preview -----------------------------------------------------
// A row carrying [data-select-href] is a link to its full record; with script
// a click, Enter or focus swaps the sibling <template> content into the
// page's [data-preview-target] and rewrites the address, so the operator
// reads the record beside the list. Without script the link navigates.
(function () {
    'use strict';
    var target = document.querySelector('[data-preview-target]');
    if (!target) {
        return;
    }
    var rows = Array.prototype.slice.call(document.querySelectorAll('[data-select-href]'));
    if (rows.length === 0) {
        return;
    }

    // A preview whose accident circumstances the page did not read names the
    // address that reads them (data-circumstances-url). The answer is kept per
    // address, a request still out when the selection moves is aborted, and
    // the text is written only into the preview that is showing that address,
    // so a late answer never lands on another row. A failed read says so
    // (data-circumstances-failed) and is asked again when the row is selected
    // again.
    var circumstances = new Map();
    var asking = null;

    function circumstancesSlot(url) {
        var slot = target.querySelector('[data-circumstances-url]');
        return slot && slot.getAttribute('data-circumstances-url') === url ? slot : null;
    }

    function showCircumstances() {
        var slot = target.querySelector('[data-circumstances-url]');
        var url = slot && slot.getAttribute('data-circumstances-url');
        if (asking && asking.url !== url) {
            asking.controller.abort();
            asking = null;
        }
        if (!url) {
            return;
        }
        if (circumstances.has(url)) {
            slot.textContent = circumstances.get(url);
            return;
        }
        if (asking) {
            return;
        }
        var request = asking = { url: url, controller: new AbortController() };
        fetch(url, { headers: { 'Accept': 'application/json' }, signal: request.controller.signal })
            .then(function (response) {
                if (!response.ok) { throw new Error('The circumstances are unavailable.'); }
                return response.json();
            })
            .then(function (answer) {
                if (typeof answer.circumstances !== 'string') { throw new Error('The circumstances are not understood.'); }
                circumstances.set(url, answer.circumstances);
                var shown = circumstancesSlot(url);
                if (shown) { shown.textContent = answer.circumstances; }
            })
            .catch(function (error) {
                if (error.name === 'AbortError') { return; }
                var shown = circumstancesSlot(url);
                if (shown) { shown.textContent = shown.getAttribute('data-circumstances-failed'); }
            })
            .finally(function () {
                if (asking === request) { asking = null; }
            });
    }

    function select(row, moveFocus) {
        var template = row.querySelector('template');
        if (!template || !('content' in template)) {
            return;
        }
        rows.forEach(function (candidate) {
            candidate.setAttribute('aria-selected', candidate === row ? 'true' : 'false');
        });
        target.replaceChildren(template.content.cloneNode(true));
        (window.pegasusMountBinders || []).forEach(function (bind) { bind(target); });
        showCircumstances();
        var url = new URL(window.location.href);
        url.searchParams.set('selected', row.getAttribute('data-select-id') || row.getAttribute('data-select-href'));
        // Two rows of one record (an Inspection + Audit Case's two Search
        // entries) are told apart by data-select-view.
        var view = row.getAttribute('data-select-view');
        if (view) {
            url.searchParams.set('selectedView', view);
        } else {
            url.searchParams.delete('selectedView');
        }
        window.history.replaceState(null, '', url.toString());
        if (moveFocus) {
            row.focus();
        }
    }

    rows.forEach(function (row) {
        if (!row.hasAttribute('tabindex')) {
            row.setAttribute('tabindex', '0');
        }
        row.addEventListener('click', function (event) {
            if (event.target.closest('a, button')) {
                return;
            }
            event.preventDefault();
            select(row, false);
        });
        row.addEventListener('keydown', function (event) {
            if (event.key === 'Enter' && !event.target.closest('a, button')) {
                event.preventDefault();
                select(row, true);
            }
        });
        row.addEventListener('focus', function () { select(row, false); });
    });

    var initial = rows.find(function (row) { return row.getAttribute('aria-selected') === 'true'; });
    if (initial) {
        select(initial, false);
    }
})();

// --- Estimate tabs: roving tabindex ---------------------------------------------
// Bound by root, so a tab strip drawn again (a Case section a save redraws, a
// spec tab chosen, a lazily mounted body) moves on the arrow keys too; the tabs
// are read as a key is pressed. The Report tabs move on their own arrow keys
// (case-workspace.js), so one press moves them once.
(function () {
    'use strict';
    function bind(root) {
        root.querySelectorAll('[role="tablist"]').forEach(function (list) {
            if (list.dataset.rovingBound === 'true' || list.hasAttribute('data-report-tabs')) {
                return;
            }
            function tabs() {
                return Array.prototype.slice.call(list.querySelectorAll('[role="tab"]'));
            }
            var drawn = tabs();
            if (drawn.length === 0) {
                return;
            }
            list.dataset.rovingBound = 'true';
            function sync(active) {
                tabs().forEach(function (tab) {
                    tab.setAttribute('tabindex', tab === active ? '0' : '-1');
                });
            }
            sync(drawn.find(function (tab) { return tab.getAttribute('aria-selected') === 'true'; }) || drawn[0]);
            list.addEventListener('keydown', function (event) {
                var all = tabs();
                var at = all.indexOf(document.activeElement);
                if (at < 0) {
                    return;
                }
                var next = null;
                if (event.key === 'ArrowRight') { next = all[(at + 1) % all.length]; }
                else if (event.key === 'ArrowLeft') { next = all[(at - 1 + all.length) % all.length]; }
                else if (event.key === 'Home') { next = all[0]; }
                else if (event.key === 'End') { next = all[all.length - 1]; }
                if (next) {
                    event.preventDefault();
                    sync(next);
                    next.focus();
                }
            });
        });
    }
    bind(document);
    (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bind);
})();

// --- Image rotate ----------------------------------------------------------------
// [data-rotate] cycles the .rot-* classes on the nearest [data-rotate-target]
// (the viewer stage, a gallery item), a pure view transform the CSP-safe
// classes carry.
(function () {
    'use strict';
    var steps = ['', 'rot-90', 'rot-180', 'rot-270'];
    document.querySelectorAll('[data-rotate]').forEach(function (button) {
        button.addEventListener('click', function () {
            var scope = button.closest('.dialog, .panel, .gallery-item') || document;
            var target = scope.querySelector('[data-rotate-target]');
            if (!target) {
                return;
            }
            // An unrotated target carries no class, which is step 0; findIndex
            // skips the empty step and answers -1 there, and -1 + 1 would pick
            // the empty step again, so the first turn never happened.
            var current = Math.max(0, steps.findIndex(function (step) { return step && target.classList.contains(step); }));
            steps.forEach(function (step) { if (step) { target.classList.remove(step); } });
            var next = steps[(current + 1) % steps.length];
            if (next) {
                target.classList.add(next);
            }
        });
    });
})();

// --- Report a problem ----------------------------------------------------------
// The last ten script errors are kept for the session so a report can carry
// them; on Send the form's hidden facts are filled from the page: the window,
// whether a record is being edited, and the Case reference on screen.
(function () {
    'use strict';
    var key = 'pegasus.problem.errors';
    function read() {
        try { return JSON.parse(window.sessionStorage.getItem(key) || '[]'); } catch (error) { return []; }
    }
    function remember(text) {
        try {
            var list = read();
            list.unshift(new Date().toISOString() + ' ' + String(text).slice(0, 300));
            window.sessionStorage.setItem(key, JSON.stringify(list.slice(0, 10)));
        } catch (error) { /* storage unavailable: the report goes without them */ }
    }
    function reportRoute(form) {
        var location = new URL(window.location.href);
        var section = (location.searchParams.get('section') || '').trim().toLowerCase();
        var sections = (form.getAttribute('data-problem-case-sections') || '').split(',');
        return sections.indexOf(section) >= 0
            ? location.pathname + '?section=' + encodeURIComponent(section)
            : location.pathname;
    }
    window.addEventListener('error', function (event) {
        remember((event.message || 'error') + (event.filename ? ' @ ' + event.filename + ':' + event.lineno : ''));
    });
    window.addEventListener('unhandledrejection', function (event) {
        var reason = event.reason && event.reason.message ? event.reason.message : String(event.reason);
        remember('unhandled rejection: ' + reason);
    });
    // Delegated: the shell's form arrives with its dialog, the first time it opens.
    document.addEventListener('submit', function (event) {
        var form = event.target;
        if (!(form instanceof Element) || !form.matches('[data-problem-form]')) {
            return;
        }
        var set = function (selector, value) {
            var input = form.querySelector(selector);
            if (input) { input.value = value; }
        };
        set('[data-problem-route]', reportRoute(form));
        set('[data-problem-return]', window.location.pathname + window.location.search);
        set('[data-problem-viewport]', window.innerWidth + 'x' + window.innerHeight);
        set('[data-problem-editing]', document.querySelector('.case-record.is-editing') ? 'true' : 'false');
        set('[data-problem-errors]', JSON.stringify(read()));
        var reference = document.querySelector('.case-record .ribbon-value');
        set('[data-problem-case]', reference ? reference.textContent.trim() : '');
    }, true);
})();

// --- Files tabs ------------------------------------------------------------------
// Shared by the Case record and the Triage Case (moved from case-workspace.js).
(function () {
    'use strict';
    // ---- Files tabs --------------------------------------------------------------
    // Both panels are rendered, so with no script the section is the lists one
    // after the other; script turns the strip on and shows one at a time. The
    // chosen tab rides in the URL hash (`#case-files-<tab>`), which the Custody
    // redirects name too, so a tag/untag/create lands back on Images. A tab
    // set may hold another (the Triage Case's Files inside its page tabs):
    // each strip and panel belongs to its nearest wrap, and a wrap may name
    // its own hash prefix. An inner wrap's prefix extends its outer tab's
    // (`#triage-files-<tab>`), so a reload opens the outer tab as well.
    function bindFileTabs(root) {
        Array.prototype.slice.call((root || document).querySelectorAll('[data-file-tabs-wrap]')).forEach(function (wrap) {
            if (wrap.dataset.fileTabsBound === 'true') { return; }
            function own(selector) {
                return Array.prototype.slice.call(wrap.querySelectorAll(selector)).filter(function (element) {
                    return element.closest('[data-file-tabs-wrap]') === wrap;
                });
            }
            var strip = own('[data-file-tabs]')[0];
            var panels = own('[data-file-tab-panel]');
            var buttons = strip ? Array.prototype.slice.call(strip.querySelectorAll('[data-file-tab]')) : [];
            if (!strip || !panels.length || !buttons.length) { return; }
            wrap.dataset.fileTabsBound = 'true';
            var prefix = '#' + (wrap.getAttribute('data-file-tabs-hash') || 'case-files-');
            function show(name, remember) {
                panels.forEach(function (panel) { panel.hidden = panel.getAttribute('data-file-tab-panel') !== name; });
                buttons.forEach(function (button) { button.setAttribute('aria-selected', button.getAttribute('data-file-tab') === name ? 'true' : 'false'); });
                wrap.setAttribute('data-file-tabs-active', name);
                if (remember && window.history && window.history.replaceState) {
                    window.history.replaceState(null, '', prefix + name);
                }
            }
            buttons.forEach(function (button) {
                button.addEventListener('click', function () { show(button.getAttribute('data-file-tab'), true); });
            });
            strip.hidden = false;
            wrap.classList.add('is-tabbed');
            var hash = window.location.hash || '';
            var fromHash = hash.indexOf(prefix) === 0 ? hash.slice(prefix.length) : '';
            var named = buttons.map(function (button) { return button.getAttribute('data-file-tab'); })
                .filter(function (name) { return fromHash === name || fromHash.indexOf(name + '-') === 0; })[0];
            show(named || buttons[0].getAttribute('data-file-tab'), false);
        });
    }

    bindFileTabs(document);
    (window.pegasusMountBinders = window.pegasusMountBinders || []).push(bindFileTabs);
})();

// --- Triage Case: Record finding's tickboxes --------------------------------------
// Reply with finding answers a completed Triage, so ticking it ticks Complete
// Triage and unticking Complete Triage clears it. The handler completes before
// it opens the composer either way.
(function () {
    'use strict';
    document.addEventListener('change', function (event) {
        var box = event.target instanceof Element ? event.target : null;
        var form = box ? box.closest('form') : null;
        if (!form) { return; }
        if (box.matches('[data-triage-tick-reply]') && box.checked) {
            var complete = form.querySelector('[data-triage-tick-complete]');
            if (complete) { complete.checked = true; }
        }
        if (box.matches('[data-triage-tick-complete]') && !box.checked) {
            var reply = form.querySelector('[data-triage-tick-reply]');
            if (reply) { reply.checked = false; }
        }
    });
})();

// --- Work Centre links carry a saved Mine scope -----------------------------------
// work-centre.js remembers Office/Mine per browser and redirects an unscoped open
// to Mine. When the saved scope is Mine, the brand and nav links to the Work
// Centre name it, so a Mine user loads the page once. Storage is read defensively.
(function () {
    'use strict';
    var scope = null;
    try {
        scope = window.localStorage.getItem('pegasus.workCentre.scope');
    } catch (error) {
        return;
    }
    if (scope !== 'mine') { return; }
    document.querySelectorAll('a.brand, a.nav-link').forEach(function (link) {
        if (link.pathname === '/' && !link.search) {
            link.search = '?scope=mine';
        }
    });
})();
