/* Statistics: the rest of a top list on a phone, and the name of the chart in the browser's time zone, like the times of the page itself (matcadTime in matcad.js).
   data-mc-aria is a text with {0}, {1}, ... for the instants in data-mc-aria-times; without script the name has the UTC times. */
(function () {
  'use strict';

  Array.prototype.forEach.call(document.querySelectorAll('[data-mc-aria]'), function (el) {
    if (!el.getAttribute('data-mc-aria')) { return; }
    var times = (el.getAttribute('data-mc-aria-times') || '').split(' ');
    var kind = el.getAttribute('data-mc-aria-kind');
    var complete = true;
    var label = el.getAttribute('data-mc-aria').replace(/\{(\d+)\}/g, function (all, index) {
      var text = window.matcadTime(times[+index], kind);
      if (!text) { complete = false; }
      return text || all;
    });
    if (complete) { el.setAttribute('aria-label', label); }
  });

  // A phone shows the first five entries of a top list (matcad.css); this shows the others and takes itself away, the focus goes to the first of them.
  document.addEventListener('click', function (e) {
    var more = e.target.closest('[data-mc-more]');
    if (!more) { return; }
    more.setAttribute('aria-expanded', 'true');
    more.parentNode.hidden = true;
    var next = document.querySelector('#' + more.getAttribute('aria-controls') + ' tbody > tr:nth-child(6) a');
    if (next) { next.focus({ preventScroll: true }); }
  });
})();
