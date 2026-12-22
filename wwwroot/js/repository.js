/* The page of a repository (Pages/Objects/Repository): while something runs in the background its line follows the progress, and the page is loaded
   again when it is done - unless somebody is filling in the form of an access. */
(function () {
  'use strict';

  const line = document.querySelector('[data-repository-activity]');
  if (!line) return;
  const text = line.querySelector('.mat-alert__body span');
  const address = new URL(location.href);
  address.searchParams.set('handler', 'Activity');

  async function look() {
    try {
      const response = await fetch(address, { headers: { Accept: 'application/json' } });
      if (response.ok) {
        const { activity } = await response.json();
        if (!activity) {
          if (!document.getElementById('access-form')) { location.reload(); return; }
          line.hidden = true;
          return;
        }
        text.textContent = activity;
      }
    } catch { /* no connection for a moment */ }
    setTimeout(look, 3000);
  }
  setTimeout(look, 3000);
})();
