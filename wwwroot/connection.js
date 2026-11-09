/* The connection to MatBu, on every page of the app:
   - the browser goes offline, or /health does not answer: the banner below the top bar says so and the dot in the menu turns red;
   - a check every 15 s (every 5 s while offline, never in a hidden tab); "Erneut verbinden" checks at once;
   - back online: the page reloads, so no number is older than the connection; a page with a changed form only offers the reload;
   - the service worker (sw.js) makes MatBu installable and shows offline.html when a page cannot be loaded at all.
   window.MatBuConnection.online tells the live scripts whether polling makes sense. */
(function () {
  'use strict';

  const banner = document.querySelector('[data-connection-banner]');
  const text = banner?.querySelector('[data-connection-text]');
  const retry = banner?.querySelector('[data-connection-retry]');
  const states = document.querySelectorAll('[data-connection-state]');
  let online = navigator.onLine;
  let wasOffline = false;
  let dirty = false;
  let timer = null;

  // A form the person changed is not thrown away by a reload.
  document.addEventListener('input', event => { if (event.target.closest('form[method="post" i]')) dirty = true; });
  document.addEventListener('submit', () => { dirty = false; });

  function render() {
    for (const state of states) {
      state.classList.toggle('offline', !online);
      const label = state.querySelector('span');
      if (label) label.textContent = online ? 'Verbunden' : 'Offline';
    }
    if (!banner) return;
    banner.hidden = online && !(wasOffline && dirty);
    banner.classList.toggle('reconnected', online);
    if (text) {
      text.textContent = online
        ? 'Die Verbindung ist wieder da. Lade die Seite neu, sobald deine Eingaben gespeichert sind.'
        : 'Keine Verbindung zu MatBu. Die Ansicht wird aktualisiert, sobald die Verbindung zurück ist.';
    }
    if (retry) retry.lastChild.textContent = online ? 'Neu laden' : 'Erneut verbinden';
  }

  function setOnline(value) {
    if (value === online) return;
    online = value;
    if (!online) {
      wasOffline = true;
    } else if (wasOffline && !dirty) {
      location.reload();
      return;
    }
    render();
    document.dispatchEvent(new CustomEvent(online ? 'matbu:online' : 'matbu:offline'));
    schedule();
  }

  async function check() {
    if (!navigator.onLine) { setOnline(false); return; }
    try {
      // Any answer means MatBu is there (even an error); only a network failure means it is not.
      await fetch('/health', { cache: 'no-store', credentials: 'same-origin' });
      setOnline(true);
    } catch {
      setOnline(false);
    }
  }

  function schedule() {
    window.clearTimeout(timer);
    if (document.hidden) return;
    timer = window.setTimeout(async () => { await check(); schedule(); }, online ? 15000 : 5000);
  }

  retry?.addEventListener('click', () => {
    if (online) { location.reload(); return; }
    check();
  });
  window.addEventListener('online', () => check());
  window.addEventListener('offline', () => setOnline(false));
  document.addEventListener('visibilitychange', () => { if (!document.hidden) { check(); schedule(); } });

  window.MatBuConnection = { get online() { return online; } };
  render();
  schedule();

  if ('serviceWorker' in navigator) {
    window.addEventListener('load', () => navigator.serviceWorker.register('/sw.js').catch(() => { /* not installable here (http on a LAN address) */ }));
  }
})();
