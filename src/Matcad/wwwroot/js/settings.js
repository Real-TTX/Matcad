/* Matcad · Settings: the names of the chosen countries, and the tabs. The tabs are links, one page each. On a narrow screen their bar scrolls sideways (the toolkit's), so the tab of the page
   is brought into view - without it the Backup tab would be off the edge and nothing would say where you are. */
(function () {
  'use strict';

  // The picker names one or two countries and only counts more: the names stand under it, in its own order (as the server writes them).
  var chosen = document.querySelector('[data-mc-chosen]');
  var codes = chosen && document.getElementById(chosen.getAttribute('data-mc-chosen'));
  if (codes) {
    codes.addEventListener('change', function () {
      var values = codes.value.split(/[\s,;]+/);
      var names = Array.prototype.filter.call(codes.closest('.mat-field').querySelectorAll('.mat-picker__option[data-value]'), function (o) {
        return values.indexOf(o.getAttribute('data-value')) >= 0;
      }).map(function (o) { return o.textContent.trim(); });
      var max = parseInt(chosen.getAttribute('data-mc-chosen-max'), 10);
      chosen.hidden = names.length < parseInt(chosen.getAttribute('data-mc-chosen-from'), 10);
      chosen.textContent = names.slice(0, max).join(', ') + (names.length > max ? ' and ' + (names.length - max) + ' more' : '');
    });
  }

  var bar = document.querySelector('nav.mat-tabs[data-mc-tabs]');
  var current = bar && bar.querySelector('.mat-tab[aria-current="page"]');
  if (!current || bar.scrollWidth <= bar.clientWidth) { return; }
  // the tab in the middle of the bar where it can be; only the bar moves, not the page
  var left = current.getBoundingClientRect().left - bar.getBoundingClientRect().left + bar.scrollLeft;
  bar.scrollLeft = Math.max(0, left - (bar.clientWidth - current.offsetWidth) / 2);
})();
