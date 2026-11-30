/* The live request log (the dashboard and /Logs, markup in Pages/Shared/_LiveLog.cshtml): one EventSource on /logs/stream, the newest line on top.
   Pause keeps what is shown and collects what arrives (the newest 500 lines); Resume puts them on top. The filters only hide lines.
   Only a page with #log-stream opens the stream: while the live log is switched off the page renders none. */
(function () {
  'use strict';

  var stream = document.getElementById('log-stream');
  if (!stream || !window.EventSource) { return; }

  var BUFFER = 500;
  var lines = stream.querySelector('.mc-log__lines');
  var waiting = lines.querySelector('.mc-log__empty');
  var none = document.getElementById('log-none');
  var statusEl = document.getElementById('log-status');
  var pauseBtn = document.getElementById('log-pause');
  var clearBtn = document.getElementById('log-clear');
  var query = document.getElementById('log-q');
  var credit = document.getElementById('log-attribution');
  var segButtons = Array.prototype.slice.call(document.querySelectorAll('[data-log-filter]'));
  var maxLines = parseInt(stream.getAttribute('data-max-lines'), 10) || 200;
  // matcad.js watches the connection to the server; without it the log still works, it just cannot tell the server is gone.
  var conn = window.matcadConnection || { probe: function () { }, isOffline: function () { return false; } };

  var state = 'connecting'; // connecting, live, reconnecting, off
  var paused = false;
  var buffer = [];          // entries that arrived while paused, oldest first
  var dropped = false;      // more than BUFFER arrived while paused
  var replace = false;      // the stream started again while paused: on Resume the list starts over (the server sends its latest entries again)
  var onlyErrors = false;
  var text = '';
  var closed = false;

  // ---------------------------------------------------------------- the state: the pill and the pause button

  function render() {
    if (statusEl) {
      var tone = '';
      var label;
      if (state === 'off') { label = 'Off'; }
      else if (paused) {
        tone = ' mat-pill--plain';
        label = 'Paused' + (buffer.length ? ' · ' + (dropped ? BUFFER + '+' : buffer.length) + ' new' : '');
      }
      else if (state === 'live') { tone = ' mat-pill--ok'; label = 'Live'; }
      else if (state === 'reconnecting') { tone = ' mat-pill--warn'; label = 'Reconnecting'; }
      else { tone = ' mat-pill--busy'; label = 'Connecting'; }
      statusEl.className = 'mat-pill' + tone;
      statusEl.textContent = label;
    }
    if (pauseBtn) {
      pauseBtn.setAttribute('aria-pressed', paused ? 'true' : 'false');
      pauseBtn.disabled = state === 'off';
      var use = pauseBtn.querySelector('use');
      if (use) { use.setAttribute('href', paused ? '#mat-i-play' : '#mat-i-pause'); }
      pauseBtn.querySelector('span').textContent = paused ? 'Resume' : 'Pause';
      var badge = pauseBtn.querySelector('.mat-badge');
      if (paused && buffer.length) {
        if (!badge) {
          badge = document.createElement('span');
          badge.className = 'mat-badge';
          pauseBtn.appendChild(badge);
        }
        badge.textContent = (dropped ? BUFFER + '+' : String(buffer.length));
        var hint = document.createElement('span');
        hint.className = 'mat-sr-only';
        hint.textContent = ' new';
        badge.appendChild(hint);
      } else if (badge) {
        badge.remove();
      }
    }
  }

  function setState(next) { state = next; render(); }

  // ---------------------------------------------------------------- lines

  var pad = function (n) { return (n < 10 ? '0' : '') + n; };

  function cell(cls, value) {
    var span = document.createElement('span');
    span.className = cls;
    span.textContent = value == null ? '' : String(value);
    return span;
  }

  function lineOf(e) {
    var d = new Date(e.timestamp + (/[zZ]|[+-]\d\d:?\d\d$/.test(e.timestamp) ? '' : 'Z'));
    var status = Number(e.status) || 0;
    var row = document.createElement('div');
    row.className = 'mc-log__line';
    row.setAttribute('data-error', status >= 400 ? 'true' : 'false');
    row.setAttribute('data-text', ((e.host || '') + (e.path || '') + ' ' + (e.remoteIp || '')).toLowerCase());
    row.appendChild(cell('mc-log__time', isNaN(d.getTime()) ? '' : pad(d.getHours()) + ':' + pad(d.getMinutes()) + ':' + pad(d.getSeconds())));
    row.appendChild(cell('mc-log__method', e.method));
    var url = document.createElement('span');
    url.className = 'mc-log__url';
    url.appendChild(cell('mc-log__host', e.host));
    url.appendChild(cell('mc-log__path', e.path));
    row.appendChild(url);
    row.appendChild(cell('mc-log__status mc-log__st-' + Math.floor(status / 100), status));
    row.appendChild(cell('mc-log__dur', Math.round(Number(e.durationMs) || 0) + ' ms'));
    row.appendChild(cell('mc-log__ip', e.remoteIp));
    row.appendChild(cell('mc-log__cc', e.country || ''));
    if (e.country) { showCountries(); }
    return row;
  }

  // The country column (and on /Logs the credit of the GeoIP data) appears with the first entry that has a country.
  function showCountries() {
    stream.classList.add('mc-log--cc');
    if (credit) { credit.hidden = false; }
  }

  function matches(row) {
    if (onlyErrors && row.getAttribute('data-error') !== 'true') { return false; }
    return !text || row.getAttribute('data-text').indexOf(text) >= 0;
  }

  // Says so when lines are there but the filter hides all of them.
  function updateNone() {
    if (!none) { return; }
    var shown = lines.querySelector('.mc-log__line:not([hidden])');
    none.hidden = !!shown || !lines.querySelector('.mc-log__line');
  }

  function add(entries) {
    if (!entries.length) { return; }
    if (waiting && waiting.parentNode) { waiting.remove(); }
    var fragment = document.createDocumentFragment();
    // Oldest first in, so the newest ends on top.
    for (var i = entries.length - 1; i >= 0; i--) {
      var row = lineOf(entries[i]);
      row.hidden = !matches(row);
      fragment.appendChild(row);
    }
    lines.insertBefore(fragment, lines.firstChild);
    while (lines.childElementCount > maxLines) { lines.removeChild(lines.lastChild); }
    updateNone();
  }

  function startOver() {
    lines.textContent = '';
    if (waiting) { lines.appendChild(waiting); }
    updateNone();
  }

  function receive(entry) {
    if (!paused) { add([entry]); return; }
    buffer.push(entry);
    if (buffer.length > BUFFER) { buffer.shift(); dropped = true; }
    render();
  }

  function resume() {
    paused = false;
    if (replace) { startOver(); replace = false; }
    add(buffer);
    buffer = [];
    dropped = false;
    render();
  }

  // ---------------------------------------------------------------- the controls

  if (pauseBtn) {
    pauseBtn.addEventListener('click', function () {
      if (paused) { resume(); } else { paused = true; render(); }
    });
  }

  if (clearBtn) {
    clearBtn.addEventListener('click', function () {
      buffer = [];
      dropped = false;
      startOver();
      render();
    });
  }

  function applyFilter() {
    Array.prototype.forEach.call(lines.querySelectorAll('.mc-log__line'), function (row) { row.hidden = !matches(row); });
    updateNone();
  }

  segButtons.forEach(function (btn) {
    btn.addEventListener('click', function () {
      onlyErrors = btn.getAttribute('data-log-filter') === 'errors';
      segButtons.forEach(function (b) { b.setAttribute('aria-pressed', b === btn ? 'true' : 'false'); });
      applyFilter();
    });
  });

  if (query) {
    query.addEventListener('input', function () {
      text = query.value.trim().toLowerCase();
      applyFilter();
    });
  }

  // ---------------------------------------------------------------- the stream

  var es = new EventSource('/logs/stream');
  // What was collected while paused is shown: nothing more will come.
  var stop = function () { closed = true; es.close(); if (paused) { resume(); } setState('off'); };
  document.addEventListener('matcad:offline', function () { if (!closed) { setState('reconnecting'); } });

  // Every (re)connection starts with the server's latest entries again: begin from an empty list, so nothing shows twice.
  // While paused the shown lines stay; what comes now is collected and replaces them on Resume.
  es.onopen = function () {
    if (paused) {
      buffer = [];
      dropped = false;
      replace = true;
    } else {
      startOver();
    }
    setState('live');
    if (conn.isOffline()) { conn.probe(); }
  };

  es.onmessage = function (ev) {
    var entry;
    try { entry = JSON.parse(ev.data); } catch (err) { return; /* skip a damaged line */ }
    receive(entry);
  };

  // The live log was switched off while the page was open.
  es.addEventListener('off', stop);

  es.onerror = function () {
    // A stream the server refused (204 when the live log is off, the sign-in page after a sign-out) is not tried again: no probing loop,
    // one look at the server only (a proxy's 502 while Matcad restarts also ends the stream; then the connection banner takes over).
    if (closed) { return; }
    if (es.readyState === EventSource.CLOSED) { stop(); conn.probe(); return; }
    setState('reconnecting');
    // EventSource retries by itself; the probe tells whether the whole server is gone or just this stream.
    conn.probe();
  };

  render();
})();
