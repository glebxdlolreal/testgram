/* Match the browser toolbar to the current page theme where supported. */
(function () {
  'use strict';
  var root = document.documentElement;
  var meta = document.querySelector('meta[name="theme-color"]');
  if (!meta) {
    meta = document.createElement('meta');
    meta.name = 'theme-color';
    document.head.appendChild(meta);
  }
  function sync() {
    var color = getComputedStyle(root).getPropertyValue('--bg').trim();
    if (color) meta.content = color;
  }
  sync();
  new MutationObserver(sync).observe(root, { attributes: true, attributeFilter: ['data-theme'] });
  var system = window.matchMedia('(prefers-color-scheme: dark)');
  if (system.addEventListener) system.addEventListener('change', sync);
  else system.addListener(sync);
  /* --bg animates during theme changes: finish with its final colour. */
  root.addEventListener('transitionend', function (event) {
    if (event.target === root && event.propertyName === '--bg') sync();
  });
})();
