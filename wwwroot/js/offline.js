/* The offline page (offline.html, shown by sw.js): checks /health every 5 seconds and on "Erneut versuchen", and loads the page that was asked
   for as soon as MatBu answers again. */
(function () {
  'use strict';
  const status = document.getElementById('offline-status');
  let busy = false;

  function check() {
    if (busy) return;
    busy = true;
    status.textContent = 'Verbinde …';
    fetch('/health', { cache: 'no-store' })
      .then(() => location.reload())
      .catch(() => { status.textContent = 'Noch keine Verbindung. Nächster Versuch in 5 Sekunden.'; })
      .finally(() => { busy = false; });
  }

  document.getElementById('offline-retry').addEventListener('click', check);
  window.addEventListener('online', check);
  setInterval(() => { if (!document.hidden) check(); }, 5000);
})();
