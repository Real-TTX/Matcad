/* The live request log (the dashboard and /Logs, markup in Pages/Shared/_LiveLog.cshtml): one EventSource on /logs/stream, the newest line on top.
   Pause keeps what is shown and collects what arrives (the newest 500 lines); Resume puts them on top. The filters only hide lines.
   Only a page with #log-stream opens the stream: while the live log is switched off the page renders none. A hidden tab closes its stream after
   a few seconds and opens it again when it shows; a session that ends reloads the page (to the sign-in). */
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

  var state = 'connecting'; // connecting, live, reconnecting, disconnected (tried again once the server answers), off (switched off)
  var paused = false;
  var buffer = [];          // entries that arrived while paused, oldest first
  var dropped = false;      // more than BUFFER arrived while paused
  var replace = false;      // the stream started again while paused: on Resume the list starts over (the server sends its latest entries again)
  var kind = 'all';         // 4 or 5: only the lines with such a status, blocked: what a rule of Matcad refused (no error, so not among the 4xx)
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
      else if (state === 'disconnected') { tone = ' mat-pill--error'; label = 'Disconnected'; }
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

  function titled(node, value) {
    if (value) { node.title = String(value); }
    return node;
  }

  // A value that opens the statistics of just it.
  function link(cls, value, filter, text) {
    var a = document.createElement(value ? 'a' : 'span');
    a.className = cls + ' mc-quiet';
    a.textContent = text || '';
    if (value) { a.href = '/Statistics?' + filter + '=' + encodeURIComponent(value); }
    return a;
  }

  // Every value goes in as text, never as HTML: hosts and paths come from the visitors.
  function lineOf(e) {
    var d = new Date(e.timestamp + (/[zZ]|[+-]\d\d:?\d\d$/.test(e.timestamp) ? '' : 'Z'));
    var status = Number(e.status) || 0;
    var row = document.createElement('div');
    row.className = 'mc-log__line' + ((e.remoteIp || '').length > 15 ? ' mc-log__line--v6' : '');
    row.setAttribute('data-kind', e.refusal ? 'blocked' : String(Math.floor(status / 100)));
    row.setAttribute('data-text', [(e.host || '') + (e.path || ''), e.remoteIp, e.method, status, e.country, e.countryName, e.refusal ? 'blocked ' + (e.refusalName || '') : '']
      .join(' ').toLowerCase());
    row.appendChild(cell('mc-log__time', isNaN(d.getTime()) ? '' : pad(d.getHours()) + ':' + pad(d.getMinutes()) + ':' + pad(d.getSeconds())));
    row.appendChild(cell('mc-log__method', e.method));
    var url = document.createElement('span');
    url.className = 'mc-log__url';
    url.appendChild(titled(link('mc-log__host', e.host, 'host', e.host), e.host));
    var path = titled(cell('mc-log__path', e.path), e.path);
    if (e.refusal) {
      // The reason beside the path: a tooltip alone never reaches a phone or a screen reader.
      path.textContent = '';
      path.classList.add('mc-log__path--rule');
      path.appendChild(cell('mc-log__what', e.path));
      path.appendChild(document.createTextNode(' '));
      path.appendChild(cell('mc-log__rule', e.refusalName || 'Blocked'));
    }
    url.appendChild(path);
    row.appendChild(url);
    if (e.refusal) { row.appendChild(titled(cell('mc-log__status mc-log__why', status), 'Blocked: ' + (e.refusalName || ''))); }
    else { row.appendChild(cell('mc-log__status mc-log__st-' + Math.floor(status / 100), status)); }
    row.appendChild(cell('mc-log__dur', Math.round(Number(e.durationMs) || 0) + ' ms'));
    row.appendChild(titled(link('mc-log__ip', e.remoteIp, 'client', e.remoteIp), e.remoteIp));
    row.appendChild(titled(link('mc-log__cc', e.country, 'country', e.country), e.countryName));
    // In a narrow card the address is cut after two lines: there the reason has a line of its own (the style sheet shows one of the two).
    if (e.refusal) { row.appendChild(cell('mc-log__rule mc-log__rule--line', e.refusalName || 'Blocked')); }
    if (e.country) { showCountries(); }
    return row;
  }

  // The country column (and on /Logs the credit of the GeoIP data) appears with the first entry that has a country.
  function showCountries() {
    stream.classList.add('mc-log--cc');
    if (credit) { credit.hidden = false; }
  }

  function matches(row) {
    if (kind !== 'all' && row.getAttribute('data-kind') !== kind) { return false; }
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

  function choose(btn) {
    kind = btn.getAttribute('data-log-filter');
    segButtons.forEach(function (b) { b.setAttribute('aria-pressed', b === btn ? 'true' : 'false'); });
  }

  // /Logs?q=app.example.com&show=blocked: other pages open the log with a filter, and a reload keeps it.
  function remember() {
    if (!query) { return; }
    var p = new URLSearchParams();
    if (query.value.trim()) { p.set('q', query.value.trim()); }
    if (kind !== 'all') { p.set('show', kind); }
    var s = p.toString();
    history.replaceState(history.state, '', location.pathname + (s ? '?' + s : ''));
  }

  if (query) {
    var given = new URLSearchParams(location.search);
    if (given.get('q')) { query.value = given.get('q'); }
    text = query.value.trim().toLowerCase();
    segButtons.forEach(function (b) { if (b.getAttribute('data-log-filter') === given.get('show')) { choose(b); } });
  }

  segButtons.forEach(function (btn) {
    btn.addEventListener('click', function () { choose(btn); applyFilter(); remember(); });
  });

  if (query) {
    query.addEventListener('input', function () {
      text = query.value.trim().toLowerCase();
      applyFilter();
      remember();
    });
  }

  // ---------------------------------------------------------------- the stream

  var es = null;            // the open EventSource, null while there is none (hidden tab, waiting to reconnect)
  var asleep = false;       // the tab is hidden: the stream is closed until it shows again
  var retryTimer = null;
  var retryDelay = 2000;    // the wait before the next try after a refused stream, doubled up to 30 s; back to 2 s once a stream opens
  var hideTimer = null;
  var HIDE_AFTER = 5000;    // a quick look at another tab keeps the stream
  var RELOADED = 'mc-livelog-reloaded';

  // "Off" is said only when the live log was switched off (the server's 'off' event or its 204). What was collected while paused is shown:
  // nothing more will come.
  function stop() {
    closed = true;
    clearTimeout(retryTimer);
    disconnect();
    if (paused) { resume(); }
    setState('off');
  }

  function disconnect() {
    if (es) { es.close(); es = null; }
  }

  // The session ended (signed out in another tab, password changed, user deleted): the page loads again and lands on the sign-in, which
  // brings the user back here.
  function signedOut() {
    clearTimeout(retryTimer);
    disconnect();
    // Never a loop of reloads: a stream refused again right after one (a page that loads while its stream does not) waits like a lost connection.
    var last = 0;
    try {
      last = Number(sessionStorage.getItem(RELOADED)) || 0;
      sessionStorage.setItem(RELOADED, String(Date.now()));
    } catch (err) { /* no storage: reload anyway */ }
    if (Date.now() - last < 30000) { disconnected(); return; }
    closed = true;
    location.reload();
  }

  function connect() {
    if (closed || asleep || es) { return; }
    var source = new EventSource('/logs/stream');
    es = source;

    // Every (re)connection starts with the server's latest entries again: begin from an empty list, so nothing shows twice.
    // While paused the shown lines stay; what comes now is collected and replaces them on Resume.
    source.onopen = function () {
      if (es !== source) { return; }
      retryDelay = 2000;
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

    source.onmessage = function (ev) {
      var entry;
      try { entry = JSON.parse(ev.data); } catch (err) { return; /* skip a damaged line */ }
      receive(entry);
    };

    // The live log was switched off while the page was open; the session ended while the stream ran.
    source.addEventListener('off', stop);
    source.addEventListener('signedout', signedOut);

    source.onerror = function () {
      if (closed || es !== source) { return; }
      if (source.readyState === EventSource.CLOSED) {
        // The browser gave up: the answer was no stream (204, a redirect to the sign-in, a proxy's 502). Which one decides what follows.
        disconnect();
        refused();
        return;
      }
      setState('reconnecting');
      // EventSource retries by itself; the probe tells whether the whole server is gone or just this stream.
      conn.probe();
    };
  }

  // Asks once more without following a redirect and looks only at the answer's head: 204 = the live log is off; a redirect = the session is
  // gone (or the account has to do something first) and the page follows it; anything else (a 502, no answer) = disconnected, tried again
  // once /healthz answers.
  function refused() {
    setState('reconnecting');
    var ctl = window.AbortController ? new AbortController() : null;
    var timeout = setTimeout(function () { if (ctl) { ctl.abort(); } }, 6000);
    fetch('/logs/stream', { redirect: 'manual', cache: 'no-store', credentials: 'same-origin', signal: ctl ? ctl.signal : undefined })
      .then(function (r) {
        clearTimeout(timeout);
        if (ctl) { ctl.abort(); } // a 200 is a stream that would never end: only its head was wanted
        if (closed || es) { return; } // a stream opened meanwhile (the tab was shown again) says for itself how it goes
        if (r.status === 204) { stop(); return; }
        if (r.type === 'opaqueredirect' || r.status === 401 || r.status === 403) { signedOut(); return; }
        if (r.ok) { connect(); return; } // the stream works again
        disconnected();
      })
      .catch(function () { clearTimeout(timeout); if (!closed && !es) { disconnected(); conn.probe(); } });
  }

  function disconnected() {
    setState('disconnected');
    scheduleReconnect();
  }

  function scheduleReconnect() {
    clearTimeout(retryTimer);
    if (closed || asleep) { return; }
    retryTimer = setTimeout(function () {
      fetch('/healthz', { cache: 'no-store', credentials: 'omit' })
        .then(function (r) { if (!r.ok) { throw new Error('HTTP ' + r.status); } if (!closed && !asleep && !es) { setState('connecting'); connect(); } })
        .catch(function () { if (!es) { scheduleReconnect(); } });
    }, retryDelay);
    retryDelay = Math.min(retryDelay * 2, 30000);
  }

  // A hidden tab gives its connection back after a few seconds: the browser has six per server over HTTP/1.1 (Matcad's own port), and a stream
  // in every background tab would leave none for the pages. Shown again, the stream opens again and the server sends its latest entries.
  function onVisibility() {
    if (closed) { return; }
    clearTimeout(hideTimer);
    if (document.hidden) {
      hideTimer = setTimeout(function () {
        if (!document.hidden || closed) { return; }
        asleep = true;
        clearTimeout(retryTimer);
        disconnect();
      }, HIDE_AFTER);
    } else if (asleep) {
      asleep = false;
      retryDelay = 2000;
      setState('connecting');
      connect();
    }
  }

  document.addEventListener('visibilitychange', onVisibility);
  document.addEventListener('matcad:offline', function () { if (!closed && !asleep) { setState('reconnecting'); } });

  render();
  connect();
  if (document.hidden) { onVisibility(); }
})();
