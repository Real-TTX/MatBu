/* The page of a repository (Pages/Objects/Repository): while something runs in the background its lines follow the progress, and the page is loaded
   again when the work that blocks its buttons is done - unless somebody is filling in the form of an access. */
(function () {
  'use strict';

  const lines = { activity: document.querySelector('[data-repository-activity]'), copying: document.querySelector('[data-repository-copying]') };
  if (!lines.activity && !lines.copying) return;
  const address = new URL(location.href);
  address.searchParams.set('handler', 'Activity');

  async function look() {
    try {
      const response = await fetch(address, { headers: { Accept: 'application/json' } });
      if (response.ok) {
        const state = await response.json();
        if (lines.activity && !state.activity && !document.getElementById('access-form')) { location.reload(); return; }
        for (const [name, line] of Object.entries(lines)) {
          if (!line) continue;
          line.hidden = !state[name];
          line.querySelector('.mat-alert__body span').textContent = state[name];
        }
        if (Object.values(lines).every(line => !line || line.hidden)) return;
      }
    } catch { /* no connection for a moment */ }
    setTimeout(look, 3000);
  }
  setTimeout(look, 3000);
})();
