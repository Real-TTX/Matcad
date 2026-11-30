/* Matcad · Settings: the tabs are links, one page each. On a narrow screen their bar scrolls sideways (the toolkit's), so the tab of the page
   is brought into view - without it the Backup tab would be off the edge and nothing would say where you are. */
(function () {
  'use strict';
  var bar = document.querySelector('nav.mat-tabs[data-mc-tabs]');
  var current = bar && bar.querySelector('.mat-tab[aria-current="page"]');
  if (!current || bar.scrollWidth <= bar.clientWidth) { return; }
  // the tab in the middle of the bar where it can be; only the bar moves, not the page
  var left = current.getBoundingClientRect().left - bar.getBoundingClientRect().left + bar.scrollLeft;
  bar.scrollLeft = Math.max(0, left - (bar.clientWidth - current.offsetWidth) / 2);
})();
