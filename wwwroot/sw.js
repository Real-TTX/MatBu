/* MatBu service worker: the app as a PWA, small on purpose.
   - Static files (styles, scripts, icons, logo): from the cache at once, refreshed in the background (styles and scripts carry ?v=<hash>).
   - Pages always come from the network: backup states that are old would mislead. Without a network the offline page (offline.html)
     says so and reconnects by itself.
   - The API, the health checks, the downloads and every POST are never cached. */
const VERSION = 'matbu-v4';
const SHELL = [
  '/offline.html',
  '/js/offline.js',
  '/matui/matui.css',
  '/matui/matui.boot.js',
  '/css/matbu.css',
  '/img/logo/matbu-mark.svg',
  '/favicon.svg',
  '/img/favicon-32.png',
  '/img/icon-192.png',
  '/img/logo/matbu-logo.svg',
  '/img/logo/matbu-logo-dark.svg',
  '/manifest.webmanifest',
];

self.addEventListener('install', event => {
  event.waitUntil(caches.open(VERSION).then(cache => cache.addAll(SHELL)).then(() => self.skipWaiting()));
});

// The caches of an older version are removed.
self.addEventListener('activate', event => {
  event.waitUntil(caches.keys()
    .then(keys => Promise.all(keys.filter(key => key !== VERSION).map(key => caches.delete(key))))
    .then(() => self.clients.claim()));
});

function isStatic(url) {
  return /\.(css|js|svg|png|webmanifest)$/.test(url.pathname) || url.pathname === '/offline.html';
}

self.addEventListener('fetch', event => {
  const request = event.request;
  if (request.method !== 'GET') return;
  const url = new URL(request.url);
  if (url.origin !== self.location.origin || url.pathname.startsWith('/api/') || url.pathname === '/health' || url.pathname === '/sw.js') return;

  if (request.mode === 'navigate') {
    event.respondWith(fetch(request).catch(() => caches.match('/offline.html')));
    return;
  }

  if (isStatic(url)) {
    event.respondWith(caches.open(VERSION).then(cache => cache.match(request).then(hit => {
      const fresh = fetch(request)
        .then(response => { if (response.ok) cache.put(request, response.clone()); return response; })
        .catch(() => hit);
      return hit || fresh;
    })));
  }
});
