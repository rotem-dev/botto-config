/* Applies the stored color mode before the first paint (ADR-0005). Loaded from <head>, same origin: no inline script. */
(function () {
  var mode = 'system';
  try {
    var stored = window.localStorage.getItem('configuration-admin-ui.colorMode');
    if (stored === 'light' || stored === 'dark') mode = stored;
  } catch {
    /* storage blocked: follow the system */
  }
  var dark = mode === 'dark' || (mode === 'system' && !!window.matchMedia && window.matchMedia('(prefers-color-scheme: dark)').matches);
  var root = document.documentElement;
  root.classList.toggle('dark', dark);
  root.style.colorScheme = dark ? 'dark' : 'light';
})();
