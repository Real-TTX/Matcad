/* Statistics: the times of the chart, of its table and of the recent requests in the browser's time zone.
   The page writes UTC instants (<time data-mc-time="kind" datetime="...Z">) with a UTC text for a browser without script. Hours and minutes are
   shown in the local zone; a day stays the UTC day it is (the bars of a day are UTC days, and a local date could name the day before).
   The name of the chart (data-mc-aria: a text with {0}, {1}, ... for the instants in data-mc-aria-times) gets the same local times. */
(function () {
  'use strict';

  var formats = {
    hm: { hour: '2-digit', minute: '2-digit' },
    dhm: { weekday: 'short', day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit' },
    d: { day: 'numeric', month: 'short', timeZone: 'UTC' },
    wd: { weekday: 'short', day: 'numeric', month: 'short', timeZone: 'UTC' },
    dt: { day: '2-digit', month: '2-digit', hour: '2-digit', minute: '2-digit', second: '2-digit' }
  };

  function format(iso, kind) {
    var date = new Date(iso);
    if (!iso || isNaN(date.getTime()) || !formats[kind]) { return null; }
    try { return date.toLocaleString([], formats[kind]); } catch (e) { return null; }
  }

  Array.prototype.forEach.call(document.querySelectorAll('time[data-mc-time]'), function (el) {
    var text = format(el.getAttribute('datetime'), el.getAttribute('data-mc-time'));
    if (text) { el.textContent = text; }
  });

  Array.prototype.forEach.call(document.querySelectorAll('[data-mc-aria]'), function (el) {
    if (!el.getAttribute('data-mc-aria')) { return; }
    var times = (el.getAttribute('data-mc-aria-times') || '').split(' ');
    var kind = el.getAttribute('data-mc-aria-kind');
    var complete = true;
    var label = el.getAttribute('data-mc-aria').replace(/\{(\d+)\}/g, function (all, index) {
      var text = format(times[+index], kind);
      if (!text) { complete = false; }
      return text || all;
    });
    if (complete) { el.setAttribute('aria-label', label); }
  });
})();
