/* The route editor: explains what the chosen type means, offers a wildcard where a single host would get a certificate of its own,
   lets a redirect target be picked from the existing domains, names the chosen countries and opens a folded block that holds a field
   with an error. The domains that a wildcard covers come with the form (data-wildcard-parents). */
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
  var parentOf = function (h) { var i = h.indexOf('.'); return i > 0 ? h.slice(i + 1) : ''; };

  // Warn when a single host (subdomain or apex) is not covered by any wildcard route, so it would get its own individual certificate.
  function checkWildcard() {
    var nudge = $('wildcard-nudge');
    var h = (host.value || '').trim().toLowerCase().replace(/\.+$/, '');
    var labels = h.split('.').filter(Boolean).length;
    var internal = h === 'localhost' || /\.localhost$/.test(h) || /^[0-9.]+$/.test(h);
    // A subdomain (3+ labels) needs *.<immediate parent>; an apex (2 labels) is folded into its own *.<host> certificate.
    var base = labels >= 3 ? parentOf(h) : h;
    var covered = wildcardParents.some(function (p) { return p.toLowerCase() === base; });
    if (target() !== 'passthrough' && routeType() === 'single' && labels >= 2 && h.indexOf('*.') !== 0 && !internal && !covered) {
      $('wildcard-nudge-text').textContent =
        'No wildcard covers "' + h + '", so it gets a certificate of its own. A *.' + base + ' wildcard route would cover it.';
      nudge.setAttribute('data-parent', base);
      // Converting replaces this host, so it is only offered for a subdomain.
      $('wildcard-nudge-btn').hidden = labels < 3;
      nudge.hidden = false;
    } else {
      nudge.hidden = true;
    }
  }

  function applyRouteType() {
    if (target() === 'passthrough') {
      // A passthrough zone: every name below the domain, at any depth. No certificate, so no type and no nudge. The Type radios are only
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
      $('host-hint').textContent = 'Every name below the domain, at any depth. No certificate from Caddy.';
    } else if (routeType() === 'wildcard') {
      // Make the wildcard explicit: the host starts with "*.".
      var h = host.value.trim();
      if (h.indexOf('*.') !== 0) { host.value = '*.' + h.replace(/^[*.]+/, ''); }
      host.placeholder = '*.example.com';
      $('host-hint').textContent = 'Covers every direct subdomain. Needs a DNS provider.';
    } else {
      if (host.value.trim().indexOf('*.') === 0) { host.value = host.value.trim().slice(2); }
      host.placeholder = 'app.example.com';
      $('host-hint').textContent = 'One host. Its certificate comes from the HTTP challenge or a wildcard route.';
    }
    checkWildcard();
  }

  $('wildcard-nudge-btn').addEventListener('click', function () {
    var parent = $('wildcard-nudge').getAttribute('data-parent');
    if (!parent) { return; }
    var wildcard = $('route-type-wildcard');
    wildcard.checked = true;
    host.value = '*.' + parent;
    wildcard.dispatchEvent(new Event('change', { bubbles: true }));
  });

  // Redirect target: a picker of existing domains fills the address; "Another address" reveals the field for free text. A target the server
  // refused is shown in its field, with its message, whatever the picker would say.
  var url = $('FallbackUrl'), preset = $('redirect-preset'), urlGroup = $('redirect-url-group');
  function applyPreset() {
    var v = preset.value;
    if (v === '__other__') { urlGroup.hidden = false; url.focus(); }
    else { urlGroup.hidden = true; url.value = v; }
  }
  function initPreset() {
    var value = (url.value || '').trim();
    var refused = !!url.closest('.mat-field.is-invalid');
    if (!value && !refused) { preset.value = ''; urlGroup.hidden = true; }
    else if (!refused && Array.prototype.some.call(preset.options, function (o) { return o.value === value; })) { preset.value = value; urlGroup.hidden = true; }
    else { preset.value = '__other__'; urlGroup.hidden = false; }
  }

  // The countries: the picker names one or two and counts more, so the codes of all of them stand under it.
  var countries = $('RegionCountriesText'), chosen = $('region-chosen');
  function showCountries() { if (countries && chosen) { chosen.textContent = countries.value; } }

  // A field with an error inside a folded block (the extra upstreams) cannot take the focus: the block opens first. checkValidity, which
  // the toolkit calls on submit, fires "invalid" on every field that is wrong.
  form.addEventListener('invalid', function (e) {
    var folded = e.target.closest && e.target.closest('details:not([open])');
    if (folded) { folded.open = true; }
  }, true);

  Array.prototype.forEach.call(form.querySelectorAll('input[name="RouteType"], input[name="Target"]'), function (r) { r.addEventListener('change', applyRouteType); });
  host.addEventListener('input', checkWildcard);
  preset.addEventListener('change', applyPreset);
  if (countries) { countries.addEventListener('change', showCountries); }
  applyRouteType();
  initPreset();

  // Prefilled as ".example.com" (Add subdomain): the cursor goes to the start, so the user types the label first.
  if (host.value.charAt(0) === '.') { host.focus(); host.setSelectionRange(0, 0); }
})();
