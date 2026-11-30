/* The certificates page while a check runs: <span data-mc-reload="5"> loads the page again once after that many seconds, so the result shows
   without a reload by hand (A11Y-10). The new page brings the attribute again only while the check is still running.
   A search that is being typed is not thrown away: then it waits for the next pause. */
(function () {
  'use strict';

  var marker = document.querySelector('[data-mc-reload]');
  if (!marker) { return; }
  var seconds = Math.max(2, parseInt(marker.getAttribute('data-mc-reload'), 10) || 5);

  function busyTyping() {
    var el = document.activeElement;
    return !!el && /^(INPUT|TEXTAREA|SELECT)$/.test(el.tagName) && el.value !== el.defaultValue;
  }

  function reload() {
    if (busyTyping() || document.querySelector('dialog[open]')) { setTimeout(reload, seconds * 1000); return; }
    location.reload();
  }

  setTimeout(reload, seconds * 1000);
})();
