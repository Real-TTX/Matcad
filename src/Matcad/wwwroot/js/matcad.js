/* Matcad behaviour: what this app adds to the toolkit (matui.js does the theme, menus, dialogs, tabs and forms).
   Plain JavaScript, no build step; behaviour is switched on by attributes, so several of the same thing can live on one page. */
(function () {
  'use strict';

  var $ = function (sel, root) { return (root || document).querySelector(sel); };
  var $$ = function (sel, root) { return Array.prototype.slice.call((root || document).querySelectorAll(sel)); };
  var root = document.documentElement;

  // ------------------------------------------------------------------ the colour of the browser bar follows the page
  // The page colour changes with the theme (a choice, or the system); the bar of an installed app should keep its colour.

  var barColors = $$('meta[name="theme-color"]');
  function syncBarColor() {
    var color = getComputedStyle(root).getPropertyValue('--mat-bg').trim();
    if (!color) { return; }
    barColors.forEach(function (meta) { meta.setAttribute('content', color); });
  }
  syncBarColor();
  root.addEventListener('mat:theme', syncBarColor);
  if (window.matchMedia) { window.matchMedia('(prefers-color-scheme: dark)').addEventListener('change', syncBarColor); }

  // ------------------------------------------------------------------ bars of a chart: <span data-mc-value="40" data-mc-err="25"> is 40 % high,
  // and the lower 25 % of it are the errors, data-mc-ref above them what was blocked (--mc-value, --mc-err, --mc-ref in percent, for the CSS)

  $$('[data-mc-value]').forEach(function (bar) {
    [['data-mc-value', '--mc-value'], ['data-mc-err', '--mc-err'], ['data-mc-ref', '--mc-ref']].forEach(function (pair) {
      if (!bar.hasAttribute(pair[0])) { return; }
      var value = Math.max(0, Math.min(100, parseFloat(bar.getAttribute(pair[0])) || 0));
      bar.style.setProperty(pair[1], value + '%');
    });
  });

  // ------------------------------------------------------------------ times in the browser's time zone: <time data-local="kind" datetime="...Z">
  // Built from the parts, so they read the same whatever language the browser speaks (Ui.LocalTime writes the same in UTC for a page without
  // script). Kinds: datetime, seconds (datetime with the seconds), date, clock (hour and minute), day (a UTC day, which stays the day it is) and
  // ago ("4 min ago", the date after a week). The title holds the full local time.

  function two(n) { return (n < 10 ? '0' : '') + n; }

  function ago(date) {
    var seconds = (Date.now() - date.getTime()) / 1000;
    if (seconds < 60) { return 'just now'; }
    if (seconds < 3600) { return Math.floor(seconds / 60) + ' min ago'; }
    if (seconds < 86400) { return Math.floor(seconds / 3600) + ' h ago'; }
    return seconds < 7 * 86400 ? Math.floor(seconds / 86400) + ' d ago' : null;
  }

  // For the scripts of a page as well (statistics.js). Null when it is no time.
  window.matcadTime = function (iso, kind) {
    var d = new Date(iso);
    if (!iso || isNaN(d.getTime())) { return null; }
    if (kind === 'day') { return d.toISOString().slice(0, 10); }
    var day = d.getFullYear() + '-' + two(d.getMonth() + 1) + '-' + two(d.getDate());
    var clock = two(d.getHours()) + ':' + two(d.getMinutes());
    switch (kind) {
      case 'ago': return ago(d) || day;
      case 'date': return day;
      case 'clock': return clock;
      case 'seconds': return day + ' ' + clock + ':' + two(d.getSeconds());
      default: return day + ' ' + clock;
    }
  };

  function showTimes(selector) {
    $$(selector).forEach(function (el) {
      var iso = el.getAttribute('datetime');
      var kind = el.getAttribute('data-local');
      var text = window.matcadTime(iso, kind);
      if (!text) { return; }
      el.textContent = text;
      if (kind !== 'day') { el.title = window.matcadTime(iso, 'seconds'); }
    });
  }
  showTimes('time[data-local]');
  // The bars of a chart say their time and their numbers on hover: "20:00, 160 requests, 6 errors" (the pages have the numbers as text, too).
  $$('[data-mc-tip]').forEach(function (bar) {
    bar.title = (window.matcadTime(bar.getAttribute('data-mc-at'), bar.getAttribute('data-mc-kind')) || '') + ', ' + bar.getAttribute('data-mc-tip');
    if (bar.href) { bar.setAttribute('aria-label', bar.title); }
  });
  // A page that stays open does not go on saying "just now".
  if ($('time[data-local="ago"]')) { setInterval(function () { showTimes('time[data-local="ago"]'); }, 60000); }

  // ------------------------------------------------------------------ editable table rows
  // <button data-add-row="#table tbody" data-template="row-template-id"> appends a copy of the <template>;
  // <button data-remove-row> inside a row removes it. The focus never falls to the top of the page (A11Y-09): after a removal it goes to
  // the first field of the next row, else of the row before, else to the button that adds a row to that table.

  function firstField(row) { return row ? row.querySelector('input:not([type="hidden"]), select, textarea, button') : null; }

  function addButtonFor(body) {
    return $$('[data-add-row]').filter(function (b) {
      try { return $(b.getAttribute('data-add-row')) === body; } catch (err) { return false; }
    })[0] || null;
  }

  document.addEventListener('click', function (e) {
    var add = e.target.closest('[data-add-row]');
    if (add) {
      var template = document.getElementById(add.getAttribute('data-template'));
      var body = $(add.getAttribute('data-add-row'));
      if (template && body) {
        body.appendChild(template.content.cloneNode(true));
        var input = body.querySelector('tr:last-child input');
        if (input) { input.focus(); }
      }
    }
    var remove = e.target.closest('[data-remove-row]');
    if (remove) {
      var row = remove.closest('tr');
      if (!row) { return; }
      var rowBody = row.parentNode;
      var next = firstField(row.nextElementSibling) || firstField(row.previousElementSibling);
      row.remove();
      var target = next || addButtonFor(rowBody);
      if (target) { target.focus(); }
      // the form changed: an automatic refresh after a reconnect must not throw that away (told by the form itself, which every listener can take)
      var form = rowBody.closest('form');
      if (form) { form.dispatchEvent(new Event('input', { bubbles: true })); }
    }
  });

  // ------------------------------------------------------------------ connection state
  // The page that is already open stays usable, but it says so when the server cannot be reached, keeps
  // trying to reconnect, and refreshes itself afterwards so nothing stale is shown as current.

  var banner = document.getElementById('conn-banner');
  var bannerAlert = document.getElementById('conn-alert');
  var bannerText = document.getElementById('conn-banner-text');
  var retryBtn = banner && $('[data-conn-retry]', banner);
  var offline = false;
  var offlineSince = 0;
  var dirty = false;
  var retryDelay = 2000;
  var probeTimer = null;

  // Typing into a form must never be thrown away by an automatic refresh.
  document.addEventListener('input', function (e) { if (e.target.closest && e.target.closest('form[method="post"]')) { dirty = true; } });
  document.addEventListener('submit', function (e) { if (!e.defaultPrevented) { dirty = false; } });

  // A long form (data-mc-guard) is not lost with one click in the menu: the browser asks first. "unsaved": the page is the answer to a form that was
  // not saved (refused, or a test of its values), so what it shows is only here.
  var guarded = $('form[data-mc-guard]');
  if (guarded) {
    dirty = guarded.getAttribute('data-mc-guard') === 'unsaved';
    window.addEventListener('beforeunload', function (e) { if (dirty) { e.preventDefault(); } });
  }

  function showBanner(state, text, buttonText) {
    if (!banner) { return; }
    banner.setAttribute('data-state', state);
    bannerAlert.className = 'mat-alert mat-alert--' + (state === 'online' ? 'success' : 'warning');
    var use = $('use', bannerAlert);
    if (use) { use.setAttribute('href', '#mat-i-' + (state === 'online' ? 'check-circle' : 'alert')); }
    bannerText.textContent = text;
    if (retryBtn) { retryBtn.querySelector('span').textContent = buttonText; retryBtn.hidden = false; }
    banner.hidden = false;
  }

  function goOffline() {
    if (offline) { return; }
    offline = true;
    offlineSince = Date.now();
    retryDelay = 2000;
    showBanner('offline', 'No connection to Matcad. What you see may be out of date. Reconnecting...', 'Retry');
    document.dispatchEvent(new CustomEvent('matcad:offline'));
    scheduleProbe();
  }

  function goOnline() {
    if (!offline) { return; }
    offline = false;
    clearTimeout(probeTimer);
    var away = Date.now() - offlineSince;
    document.dispatchEvent(new CustomEvent('matcad:online', { detail: { away: away } }));
    if (!dirty) {
      showBanner('online', 'Back online. Refreshing...', 'Reload');
      location.reload();
    } else {
      // There are unsaved changes on this page: let the user decide.
      showBanner('online', 'Back online. Reload to see the latest data (your unsaved changes would be lost).', 'Reload');
    }
  }

  function probe() {
    var ctl = window.AbortController ? new AbortController() : null;
    var timeout = setTimeout(function () { if (ctl) { ctl.abort(); } }, 6000);
    return fetch('/healthz', { cache: 'no-store', credentials: 'omit', signal: ctl ? ctl.signal : undefined })
      .then(function (r) { clearTimeout(timeout); if (!r.ok) { throw new Error('HTTP ' + r.status); } goOnline(); })
      .catch(function () { clearTimeout(timeout); goOffline(); if (offline) { scheduleProbe(); } });
  }

  function scheduleProbe() {
    clearTimeout(probeTimer);
    probeTimer = setTimeout(probe, retryDelay);
    retryDelay = Math.min(retryDelay * 2, 30000);
  }

  window.addEventListener('offline', goOffline);
  window.addEventListener('online', function () { if (offline) { probe(); } });
  document.addEventListener('visibilitychange', function () { if (!document.hidden && offline) { probe(); } });
  document.addEventListener('click', function (e) {
    if (!banner || !e.target.closest('[data-conn-retry]')) { return; }
    // the banner has said that the changes are lost: no second question
    if (banner.getAttribute('data-state') === 'online') { dirty = false; location.reload(); } else { probe(); }
  });

  // Forms cannot be sent while the server is away: say so instead of losing the input to a browser error page.
  document.addEventListener('submit', function (e) {
    if (!offline) { return; }
    e.preventDefault();
    dirty = true;
    showBanner('offline', 'No connection. Your changes were not sent; they stay on this page until Matcad is reachable again.', 'Retry');
  }, true);

  window.matcadConnection = { markOffline: goOffline, probe: probe, isOffline: function () { return offline; } };

  // The live request log (dashboard, /Logs) is js/live-log.js; it uses window.matcadConnection.

  // ------------------------------------------------------------------ service worker (installable app, offline page)
  // Needs a secure context (HTTPS or localhost); elsewhere the app still works as a normal website.

  if ('serviceWorker' in navigator && window.isSecureContext) {
    var version = root.getAttribute('data-app-version') || '0';
    navigator.serviceWorker.register('/sw.js?v=' + encodeURIComponent(version), { scope: '/' }).catch(function () { /* optional feature */ });
  }
})();
