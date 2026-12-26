/* The login page branding of an authentication: the preview follows the fields while they change.
   The accent re-colours the preview alone, like a free colour does the page of the toolkit: the text on it is white or dark, whichever reads better.
   The logo is the Matcad logo, an address or an image of its own (LogoSource); the upload of the toolkit keeps the real file input, so its change event
   says when a file was chosen or removed. */
(function () {
  'use strict';

  var scope = document.getElementById('preview-scope');
  if (!scope) { return; }

  var $ = function (id) { return document.getElementById(id); };
  var field = function (name) { return document.querySelector('[data-preview="' + name + '"]'); };

  var color = field('color');
  var logoUrl = field('logo');
  var logoFile = $('LogoFile');
  var logoKept = $('logo-kept');
  var logoImg = $('preview-logo');
  var logoFallback = $('preview-logo-fallback');
  var fileData = '';

  function luminance(hex) {
    var v = [1, 3, 5].map(function (i) {
      var c = parseInt(hex.substr(i, 2), 16) / 255;
      return c <= 0.03928 ? c / 12.92 : Math.pow((c + 0.055) / 1.055, 2.4);
    });
    return 0.2126 * v[0] + 0.7152 * v[1] + 0.0722 * v[2];
  }

  function onAccent(hex) {
    var l = luminance(hex);
    var onWhite = 1.05 / (l + 0.05), onInk = (l + 0.05) / (luminance('#0b1020') + 0.05);
    return onWhite >= 4.5 || onWhite >= onInk ? '#ffffff' : '#0b1020';
  }

  function applyColor() {
    var v = (color.value || '').trim();
    if (/^#[0-9a-fA-F]{6}$/.test(v)) {
      scope.style.setProperty('--mat-app-accent', v);
      scope.style.setProperty('--mat-app-on-accent', onAccent(v));
    } else {
      scope.style.removeProperty('--mat-app-accent');
      scope.style.removeProperty('--mat-app-on-accent');
    }
  }

  function bindText(name, target, fallback) {
    var source = field(name);
    source.addEventListener('input', function () { target.textContent = source.value.trim() || fallback; });
  }

  // The logo the login page would show for the chosen kind: nothing (the Matcad logo), the address, or the chosen or the saved image.
  function currentLogo() {
    var chosen = document.querySelector('input[name="LogoSource"]:checked');
    var kind = chosen ? chosen.value : 'none';
    if (kind === 'url') { return logoUrl ? logoUrl.value.trim() : ''; }
    if (kind === 'upload') { return fileData || (logoKept ? logoKept.value : ''); }
    return '';
  }

  function applyLogo() {
    var src = currentLogo();
    if (src) { logoImg.src = src; logoImg.hidden = false; logoFallback.hidden = true; }
    else { logoImg.removeAttribute('src'); logoImg.hidden = true; logoFallback.hidden = false; }
  }

  bindText('title', $('preview-title'), 'app.example.com');
  bindText('text', $('preview-text'), 'Please sign in to continue.');

  // The colour picker of the toolkit writes the value and says so with these events.
  color.addEventListener('input', applyColor);
  color.addEventListener('change', applyColor);

  Array.prototype.forEach.call(document.querySelectorAll('input[name="BrandLogoLayout"]'), function (r) {
    r.addEventListener('change', function () { $('preview-brand').classList.toggle('mc-brand--top', r.value === 'top' && r.checked); });
  });
  Array.prototype.forEach.call(document.querySelectorAll('input[name="LogoSource"]'), function (r) {
    r.addEventListener('change', applyLogo);
  });

  if (logoUrl) { logoUrl.addEventListener('input', applyLogo); }
  if (logoFile) {
    logoFile.addEventListener('change', function () {
      var file = logoFile.files && logoFile.files[0];
      if (!file) { fileData = ''; applyLogo(); return; }
      var reader = new FileReader();
      reader.onload = function (e) { fileData = e.target.result; applyLogo(); };
      reader.readAsDataURL(file);
    });
  }

  // The login-page section shows only for a Matcad login (data-show-if="#Type"). The toolkit walks its [data-show-if] blocks in document order and
  // never looks at their ancestors, so the logo blocks inside the section (data-show-if="LogoSource") turn their inputs on again after the section
  // turned them off: a required, empty logo address would then block the save of a Basic Auth with an error at a field nobody can see. After
  // every pass of the toolkit (its change listener is on the document and was added first; it runs once more when the page is ready), everything
  // in the section stays hidden and off while the type is not Matcad. (The fix belongs in MatUi's refreshDependents; until a copy has it.)
  var type = $('Type');
  var loginPage = document.querySelector('[data-show-if="#Type"]');
  function keepLoginPageOff() {
    if (!type || !loginPage || type.value === 'Matcad') { return; }
    Array.prototype.forEach.call(loginPage.querySelectorAll('[data-show-if]'), function (el) { el.hidden = true; });
    Array.prototype.forEach.call(loginPage.querySelectorAll('input, select, textarea'), function (i) { i.disabled = true; });
  }
  document.addEventListener('change', keepLoginPageOff);
  if (document.readyState === 'loading') { document.addEventListener('DOMContentLoaded', keepLoginPageOff); } else { setTimeout(keepLoginPageOff, 0); }

  applyColor();
  applyLogo();
})();
