// Asking to edit a Vehicle images record a colleague is editing, and answering the ask.
//
// The Case page's request-to-edit flow over an Image Intake record's edit scope. A page that
// holds the scope, or has asked for it, long-polls the record: the holder's page learns of a
// request within a second and opens a popup only Accept or Deny closes (a hidden tab flashes its
// title and raises a desktop notification where it may), and the asking page learns of the
// answer. The asking page never claims the record because it saw it free: only an accepted
// request hands it the scope, which it then resumes as Edit record resumes its own. Every answer
// draws the page again from the server, which owns every rule.
(function () {
    'use strict';

    var watchForm = document.querySelector('[data-image-edit-watch]');
    var dialog = document.querySelector('[data-dialog="image-intake-edit-request-dialog"]');
    var askForm = document.querySelector('[data-image-request-edit]');
    var withdrawForm = document.querySelector('[data-image-edit-withdraw]');
    var WATCH_RETRY_MS = 5000;
    var editing = !!document.querySelector('[data-edit-heartbeat]');
    var stopped = false;
    var stamp = null;
    var shown = null;
    var titleFlash = null;
    var notificationAsked = false;

    function redraw() {
        stopped = true;
        window.location.href = window.location.pathname;
    }

    function post(form) {
        return fetch(form.getAttribute('action') || window.location.href, {
            method: 'POST',
            body: new FormData(form),
            credentials: 'same-origin',
            redirect: 'manual',
            headers: { 'X-Requested-With': 'fetch', 'Accept': 'application/json' }
        });
    }

    function stopTitleFlash() {
        if (titleFlash) {
            window.clearInterval(titleFlash.timer);
            document.title = titleFlash.original;
            titleFlash = null;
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

    // While the tab is not in view the holder is told twice: the title alternates every second,
    // and a desktop notification is raised once per request where permission was granted.
    function alertHiddenPage() {
        if (!shown || !document.hidden) {
            return;
        }
        startTitleFlash(shown.flash);
        if (shown.notification || !('Notification' in window) || Notification.permission !== 'granted') {
            return;
        }
        try {
            var notice = new Notification('Pegasus', { body: shown.text, tag: 'pegasus-edit-request-' + window.location.pathname });
            notice.onclick = function () {
                window.focus();
                notice.close();
            };
            shown.notification = notice;
        } catch (_) {
            // A browser that will not raise it still flashes the title.
        }
    }

    function showRequest(request) {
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
        var same = shown && shown.id === request.id;
        shown = {
            id: request.id,
            text: text,
            flash: (dialog.getAttribute('data-edit-request-flash') || '').split('{name}').join(name),
            notification: same ? shown.notification : null
        };
        if (dialog.hidden && typeof dialog.pegasusOpen === 'function') {
            var from = document.activeElement && document.activeElement !== document.body ? document.activeElement : undefined;
            dialog.pegasusOpen(from);
        }
        alertHiddenPage();
    }

    function endRequest() {
        stopTitleFlash();
        if (shown && shown.notification) {
            shown.notification.close();
        }
        shown = null;
        if (dialog && !dialog.hidden && typeof dialog.pegasusClose === 'function') {
            dialog.pegasusClose();
        }
    }

    // The page was drawn with a request already waiting: the popup is open, so the title flashes
    // and the notification is raised for it as for one the poll found.
    if (dialog && !dialog.hidden) {
        var preText = dialog.querySelector('[data-edit-request-text]');
        var preId = dialog.querySelector('[data-edit-request-id]');
        shown = {
            id: preId ? preId.value : '',
            text: preText ? preText.textContent : '',
            flash: '',
            notification: null
        };
    }

    function onWatch(answer) {
        var holder = answer.holder || null;
        var request = answer.request || null;
        if (editing) {
            // The page holds the scope: it is the holder a request asks.
            if (holder && !holder.isViewer) {
                // Someone else holds it now (a Take over anyway): draw it as it stands.
                endRequest();
                redraw();
                return;
            }
            if (request && request.state === 'pending' && !request.isViewer) {
                showRequest(request);
            } else {
                endRequest();
            }
            return;
        }
        // The asking page acts on an answer that differs from what it drew.
        var drawn = watchForm.getAttribute('data-edit-request-drawn') || '';
        var state = request && request.isViewer ? request.state : '';
        if (state === drawn) {
            return;
        }
        if (state === 'accepted' && holder && holder.isViewer) {
            var enter = document.querySelector('[data-image-edit-enter]');
            if (enter) {
                stopped = true;
                enter.requestSubmit();
                return;
            }
        }
        if (state === 'declined' && typeof window.pegasusToast === 'function') {
            var declined = watchForm.getAttribute('data-edit-request-declined-text');
            if (declined) {
                window.pegasusToast(declined);
            }
        }
        // Declined, withdrawn, unanswered (the bar then offers Take over anyway) or ended: the
        // bar draws what the viewer may do now.
        redraw();
    }

    function ask() {
        if (stopped) {
            return;
        }
        var body = new FormData(watchForm);
        if (stamp) {
            body.set('stamp', stamp);
        }
        fetch(watchForm.getAttribute('action') || window.location.href, {
            method: 'POST',
            body: body,
            credentials: 'same-origin',
            redirect: 'manual',
            headers: { 'X-Requested-With': 'fetch' }
        }).then(function (response) {
            if (stopped) {
                return;
            }
            // A redirect answer is the sign-in page, and 403 or 404 a record this page may no
            // longer watch: the watch ends.
            if (response.type === 'opaqueredirect' || response.status === 403 || response.status === 404) {
                stopped = true;
                return;
            }
            if (!response.ok) {
                window.setTimeout(ask, WATCH_RETRY_MS);
                return;
            }
            return response.text().then(function (text) {
                if (stopped) {
                    return;
                }
                // An empty answer is the host restarting: ask again once it is back.
                var answer = null;
                try { answer = text ? JSON.parse(text) : null; } catch (_) { answer = null; }
                if (!answer) {
                    window.setTimeout(ask, WATCH_RETRY_MS);
                    return;
                }
                if (answer.stamp) {
                    stamp = answer.stamp;
                }
                onWatch(answer);
                ask();
            });
        }).catch(function () {
            // A faulted ask says nothing about the record.
            if (!stopped) {
                window.setTimeout(ask, WATCH_RETRY_MS);
            }
        });
    }

    if (watchForm) {
        ask();
    }

    document.addEventListener('visibilitychange', function () {
        if (document.hidden) {
            alertHiddenPage();
        } else {
            stopTitleFlash();
        }
    });

    // Permission for the notification is asked once, on the first gesture while editing.
    function askNotificationPermission() {
        if (notificationAsked || !editing) {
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
    document.addEventListener('pointerdown', askNotificationPermission, true);
    document.addEventListener('keydown', askNotificationPermission, true);

    // The popup is a decision, not a notice: Escape and a click beside it, which close every
    // other dialog, do nothing here. Capture on the window runs before the dialog's listeners.
    window.addEventListener('keydown', function (event) {
        if (event.key === 'Escape' && dialog && !dialog.hidden) {
            event.preventDefault();
            event.stopPropagation();
        }
    }, true);
    window.addEventListener('click', function (event) {
        if (dialog && !dialog.hidden && event.target === dialog) {
            event.stopPropagation();
        }
    }, true);

    // Accept or Deny. Accept hands the scope over, so the page then draws the record read-only
    // with the one asking editing; Deny closes the popup and editing carries on. A request
    // already gone, or a scope already lost, draws the record as it stands.
    document.addEventListener('submit', function (event) {
        var form = event.target;
        if (!(form instanceof HTMLFormElement) || !form.hasAttribute('data-edit-request-form')) {
            return;
        }
        event.preventDefault();
        if (!dialog || dialog.getAttribute('data-edit-request-answering') === 'true') {
            return;
        }
        var accept = form.getAttribute('data-edit-request-form') === 'accept';
        dialog.setAttribute('data-edit-request-answering', 'true');
        post(form).then(function (response) {
            dialog.removeAttribute('data-edit-request-answering');
            if (response.status === 204 && !accept) {
                endRequest();
                return;
            }
            if (response.status === 204 || response.status === 409) {
                redraw();
                return;
            }
            throw new Error('The server could not confirm the answer.');
        }).catch(function () {
            dialog.removeAttribute('data-edit-request-answering');
            if (typeof window.pegasusToast === 'function') {
                window.pegasusToast('The server could not confirm the answer.');
            }
        });
    });

    // Ask to edit posts by fetch and the page is drawn again from the record: the waiting line
    // once the request is raised, or what the record now offers.
    if (askForm) {
        askForm.addEventListener('submit', function (event) {
            event.preventDefault();
            if (askForm.getAttribute('data-inplace-submitting') === 'true') {
                return;
            }
            askForm.setAttribute('data-inplace-submitting', 'true');
            post(askForm).then(function () {
                redraw();
            }).catch(function () {
                askForm.removeAttribute('data-inplace-submitting');
                if (typeof window.pegasusToast === 'function') {
                    window.pegasusToast('The server could not confirm the request.');
                }
            });
        });
    }

    // As the asking page goes, a request nobody is waiting on is withdrawn.
    window.addEventListener('pagehide', function () {
        if (withdrawForm && !stopped && typeof navigator.sendBeacon === 'function') {
            navigator.sendBeacon(withdrawForm.getAttribute('action') || window.location.href, new FormData(withdrawForm));
        }
    });
}());
