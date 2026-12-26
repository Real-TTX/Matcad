/* The route editor: says what the host stands for and where its certificate comes from, asks about the TLS check only for an https:// address,
   keeps the summaries of the folded blocks up to date, and brings the first refused field into view, out of its folded block.
   The domains that a wildcard covers come with the form (data-wildcard-parents). */
(function () {
  'use strict';

  var form = document.getElementById('route-form');
  var host = document.getElementById('Host');
  if (!form || !host) { return; }

  var $ = function (id) { return document.getElementById(id); };
  var wildcardParents = [];
  try { wildcardParents = JSON.parse(form.getAttribute('data-wildcard-parents') || '[]'); } catch (e) { /* no wildcard known */ }

  var routeType = function () { var on = form.querySelector('input[name="RouteType"]:checked'); return on ? on.value : 'single'; };
  var target = function () { var on = form.querySelector('input[name="Target"]:checked'); return on ? on.value : 'proxy'; };

  // What the host stands for: the certificate of a single one, or the names a wildcard and a passthrough zone take.
  function hostHint() {
    if (target() === 'passthrough') { return 'All names below this domain; the service shows its own certificate.'; }
    if (routeType() === 'wildcard') { return 'Covers every direct subdomain.'; }
    var h = host.value.trim().toLowerCase().replace(/\.+$/, '');
    var labels = h.split('.').filter(Boolean).length;
    var internal = /(^|\.)localhost$/.test(h) || /^[0-9.]+$/.test(h);
    if (labels < 2 || h.charAt(0) === '.' || h.indexOf('*.') === 0 || internal) { return ''; }
    // A subdomain (3+ labels) needs *.<immediate parent>; an apex (2 labels) is folded into its own *.<host> certificate.
    var base = labels >= 3 ? h.slice(h.indexOf('.') + 1) : h;
    var covered = wildcardParents.some(function (p) { return p.toLowerCase() === base; });
    return covered ? 'Covered by *.' + base + '.' : 'Gets its own certificate.';
  }
  function showHostHint() { $('host-hint').textContent = hostHint(); }

  function applyRouteType() {
    if (target() === 'passthrough') {
      // A passthrough zone: every name below the domain, at any depth. No certificate, so no type. The Type radios are only
      // hidden with their fieldset, not unchecked: a Wildcard chosen before would keep the DNS provider and the ACME e-mail (they follow the
      // checked radio) on the page and in the validation. Back to Single, and the change tells the toolkit to hide them.
      var single = $('route-type-single');
      if (routeType() === 'wildcard' && single) {
        single.checked = true;
        single.dispatchEvent(new Event('change', { bubbles: true }));
        return; // the change runs this again, now with the single type
      }
      var z = host.value.trim();
      if (z && z.indexOf('*.') !== 0) { host.value = '*.' + z.replace(/^[*.]+/, ''); }
      host.placeholder = '*.my.example.com';
    } else if (routeType() === 'wildcard') {
      // Make the wildcard explicit: the host starts with "*.".
      var h = host.value.trim();
      if (h.indexOf('*.') !== 0) { host.value = '*.' + h.replace(/^[*.]+/, ''); }
      host.placeholder = '*.example.com';
    } else {
      if (host.value.trim().indexOf('*.') === 0) { host.value = host.value.trim().slice(2); }
      host.placeholder = 'app.example.com';
    }
    showHostHint();
  }

  // The countries: the picker names one or two and counts more, so the codes of all of them stand under it.
  var countries = $('RegionCountriesText'), chosen = $('region-chosen');
  function showCountries() { if (countries && chosen) { chosen.textContent = countries.value; } }

  // "Skip TLS verification" is only asked for an https:// address of a service, or while it is on. It is hidden, not disabled: the value is posted.
  var lines = function (id) { return $(id).value.split('\n').map(function (l) { return l.trim(); }).filter(Boolean); };
  function showSkipVerify() {
    var addresses = lines('Upstream').concat(lines('ExtraUpstreamsText'));
    Array.prototype.forEach.call(form.querySelectorAll('#locations tbody tr'), function (row) {
      if (row.querySelector('[name="LocationKinds"]').value.indexOf('proxy') === 0) { addresses.push(row.querySelector('[name="LocationTargets"]').value.trim()); }
    });
    $('skip-verify').hidden = !$('InsecureSkipVerify').checked && !addresses.some(function (a) { return /^https:\/\//i.test(a); });
  }

  // What is set in a folded block, in the words the server uses (EditModel.RegionState and its neighbours).
  function showFoldStates() {
    var state = function (id, text) { $(id).querySelector('[data-fold-state]').textContent = text; };
    var mode = (form.querySelector('input[name="RegionMode"]:checked') || {}).value;
    var codes = countries.value.trim() || 'none';
    var ips = lines('AllowedIpsText').length + lines('BlockedIpsText').length;
    var more = lines('ExtraUpstreamsText').length;
    state('route-region', mode === 'off' ? 'No rule' : mode === 'allow' ? codes : mode === 'block' ? 'All but ' + codes : 'Default');
    state('route-ips', ips ? ips + (ips === 1 ? ' address' : ' addresses') : 'None');
    state('route-header', $('RequireName').value.trim() || 'None');
    state('route-balancing', [more ? more + ' more' : '', $('HealthPath').value.trim()].filter(Boolean).join(', ') || 'None');
  }

  function edited() { showSkipVerify(); showFoldStates(); }

  // A field with an error inside a folded block cannot take the focus: the block opens first. checkValidity, which
  // the toolkit calls on submit, fires "invalid" on every field that is wrong.
  form.addEventListener('invalid', function (e) {
    var folded = e.target.closest && e.target.closest('details:not([open])');
    if (folded) { folded.open = true; }
  }, true);

  // A save the server refused: to the first field it names, not back to the top. After the toolkit (it draws the button of the country picker).
  function showRefused() {
    var link = form.querySelector('[data-validation-summary]:not([hidden]) a[href^="#"]');
    var field = link && $(link.getAttribute('href').slice(1));
    if (!field) { return; }
    var folded = field.closest('details:not([open])');
    if (folded) { folded.open = true; }
    field.focus({ preventScroll: true });
    // A field near the top is in view already: scrolling would only push the summary out of it. The rest of the height is the sticky buttons.
    if (field.getBoundingClientRect().bottom > window.innerHeight * 0.75) { field.scrollIntoView({ block: 'center' }); }
  }
  if (document.readyState === 'loading') { document.addEventListener('DOMContentLoaded', showRefused); } else { showRefused(); }

  Array.prototype.forEach.call(form.querySelectorAll('input[name="RouteType"], input[name="Target"]'), function (r) { r.addEventListener('change', applyRouteType); });
  host.addEventListener('input', showHostHint);
  form.addEventListener('input', edited);
  form.addEventListener('change', edited);
  if (countries) { countries.addEventListener('change', showCountries); }
  applyRouteType();

  // The test takes only its result from the answer: the form keeps what was typed, also the header values, which the server never sends back.
  var testButton = $('route-test-run');
  function runTest(event) {
    if (!window.fetch || !window.FormData || !window.DOMParser) { return; }
    event.preventDefault();
    if (testButton.getAttribute('aria-busy') === 'true') { return; }
    testButton.setAttribute('aria-busy', 'true');
    var old = $('route-test');
    fetch(testButton.formAction, { method: 'POST', body: new FormData(form), credentials: 'same-origin', headers: { 'X-Requested-With': 'fetch' } })
      .then(function (r) { return r.ok && !r.redirected ? r.text() : ''; })
      .then(function (html) {
        testButton.removeAttribute('aria-busy');
        var result = html && new DOMParser().parseFromString(html, 'text/html').getElementById('route-test');
        // Signed out meanwhile, or the route is gone: the ordinary way shows it.
        if (!result) { testButton.removeEventListener('click', runTest); testButton.click(); return; }
        if (old) { old.remove(); }
        var main = form.querySelector('.mat-with-toc__main');
        main.insertBefore(document.importNode(result, true), main.firstChild).scrollIntoView({ block: 'start' });
      })
      .catch(function () { testButton.removeAttribute('aria-busy'); }); // no connection: the banner of matcad.js says so
  }
  if (testButton) { testButton.addEventListener('click', runTest); }

  // Another page leads to one folded block (/Routes/Edit?id=1#route-region): it is open when it comes into view.
  var asked = /^#[\w-]+$/.test(location.hash) ? $(location.hash.slice(1)) : null;
  if (asked && asked.tagName === 'DETAILS') { asked.open = true; }

  // Prefilled as ".example.com" (Add subdomain): the cursor goes to the start, so the user types the label first.
  if (host.value.charAt(0) === '.') { host.focus(); host.setSelectionRange(0, 0); }
})();
