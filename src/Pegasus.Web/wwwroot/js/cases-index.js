// Cases list (v59): a click, Enter or Space on a row (not on its reference
// link or its button) opens or closes the quick detail beneath it. Sorting,
// filtering and opening load the page again, so the address names the control
// that did it and the keyboard returns there. Without script the row's button
// and the headings are ordinary links.
(function () {
    'use strict';

    Array.prototype.forEach.call(document.querySelectorAll('tr[data-select-url]'), function (row) {
        function go() {
            window.location.assign(row.getAttribute('data-select-url'));
        }

        row.addEventListener('click', function (event) {
            if (!event.target.closest('a, button, input, select, textarea')) {
                go();
            }
        });
        row.addEventListener('keydown', function (event) {
            if ((event.key === 'Enter' || event.key === ' ') && !event.target.closest('a, button')) {
                event.preventDefault();
                go();
            }
        });
    });

    // Captured, so the address is set before site.js submits the filter form.
    Array.prototype.forEach.call(document.querySelectorAll('form[data-cases-filters]'), function (form) {
        function nameControl(event) {
            if (event.target.id) {
                form.setAttribute('action', '/Cases#' + event.target.id);
            }
        }

        form.addEventListener('change', nameControl, true);
        form.addEventListener('input', nameControl, true);
    });

    var hash = window.location.hash;
    var target = hash.indexOf('#cases-') === 0 || hash.indexOf('#queue-') === 0
        ? document.getElementById(hash.slice(1))
        : null;
    if (target) {
        target.focus();
        if (target.type === 'search') {
            target.setSelectionRange(target.value.length, target.value.length);
        }
    }
})();
