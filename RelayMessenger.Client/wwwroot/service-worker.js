// RelayMessenger service worker. Two jobs, and nothing else:
//  1. Caches packaged map layers (wwwroot/layers/) only.
//     Everything else (the app, _framework, appsettings, the MQTT WebSocket) goes straight to the network untouched, so
//     this worker can never serve a stale app build. Layers are served from the cache immediately and refreshed in the
//     background (stale-while-revalidate): an updated KMZ shows on the next visit.
//  2. Handles a tap on a message notification (`notificationclick`). The page shows the notifications itself
//     (js/notifications.js, registration.showNotification); this is not Web Push and the worker never receives a push.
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

// A tap on a notification: close it and bring the app to the conversation it names (data.conversation, an id such as
// `c:Name` or `d:123`). Every open app window is told first ({ type: 'rm-open', conversation }, picked up by
// notifications.js listen()), then the first one is focused; with no window open a new one starts at ./#open=<id>
// (Pages/Index.razor takes it). The posting comes before the focusing because focus() throws when the click isn't a real
// one (the regression run dispatches a script-made event), and waitUntil throws for such an event too: the work starts
// first and only then asks to be waited for, so it runs either way.
self.addEventListener('notificationclick', event => {
    const notification = event.notification;
    const id = notification.data && typeof notification.data.conversation === 'string' ? notification.data.conversation : '';
    notification.close();

    const work = (async () => {
        try {
            const windows = await self.clients.matchAll({ type: 'window', includeUncontrolled: true });
            if (windows.length > 0) {
                if (id) {
                    for (const client of windows) {
                        try { client.postMessage({ type: 'rm-open', conversation: id }); } catch { }
                    }
                }
                try { await windows[0].focus(); } catch { }
            } else {
                await self.clients.openWindow('./' + (id ? '#open=' + encodeURIComponent(id) : ''));
            }
        } catch { }
    })();

    try { event.waitUntil(work); } catch { }
});
