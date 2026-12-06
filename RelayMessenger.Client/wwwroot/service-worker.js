// RelayMessenger service worker: caches packaged map layers (wwwroot/layers/) only.
//
// Everything else (the app, _framework, appsettings, the MQTT WebSocket) goes straight to the network untouched, so
// this worker can never serve a stale app build. Layers are served from the cache immediately and refreshed in the
// background (stale-while-revalidate): an updated KMZ shows on the next visit.
const CACHE = 'relay-layers-v1';
const LAYERS_PATH = new URL('layers/', self.registration.scope).pathname;

self.addEventListener('install', () => self.skipWaiting());

self.addEventListener('activate', event => {
    event.waitUntil((async () => {
        for (const key of await caches.keys()) {
            if (key.startsWith('relay-layers-') && key !== CACHE) await caches.delete(key);
        }
        await self.clients.claim();
    })());
});

self.addEventListener('fetch', event => {
    const request = event.request;
    if (request.method !== 'GET') return;
    const url = new URL(request.url);
    if (url.origin !== self.location.origin || !url.pathname.startsWith(LAYERS_PATH)) return;

    event.respondWith((async () => {
        const cache = await caches.open(CACHE);
        const cached = await cache.match(request);
        const refresh = fetch(request).then(async response => {
            // Only real files: a static host may answer a missing file with its HTML fallback page.
            const type = response.headers.get('content-type') || '';
            if (response.ok && !type.startsWith('text/html')) await cache.put(request, response.clone());
            return response;
        });
        if (cached) {
            event.waitUntil(refresh.catch(() => { })); // offline: keep the cached copy
            return cached;
        }
        return refresh;
    })());
});
