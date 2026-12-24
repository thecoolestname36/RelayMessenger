// RelayMessenger service worker. Two jobs, and nothing else:
//  1. Caches packaged map layers (wwwroot/layers/) only.
//     Everything else (the app, _framework, appsettings, the MQTT WebSocket) goes straight to the network untouched, so
//     this worker can never serve a stale app build. A layer file is asked for by its version and served from the cache when
//     that very version is there; what has no version (the list of layers) comes from the network. Offline, the kept copy serves.
//  2. Push notifications (docs/push-notifications-poc-plan.md): shows what the push service sends (`push`) and brings the
//     app to the channel when the notification is tapped (`notificationclick`).
const CACHE = 'relay-layers-v1';
// The status bar and header icon of a notification: Android draws only its transparency. The bytes of badge-96.png, in here
// because a phone that has just woken up may fail to fetch a file, and Android then shows a bell. Branding/make-icons.sh
// writes this line.
const BADGE = 'data:image/png;base64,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';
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
        const cache = await caches.open(CACHE).catch(() => null); // no storage: the network alone
        // `?v=` names one version of the file (Services/MapLayerService): the copy kept under it never changes.
        const kept = url.searchParams.has('v') ? await cache?.match(request) : undefined;
        if (kept) return kept;
        try {
            const response = await fetch(request);
            // Only real files: a static host may answer a missing file with its HTML fallback page.
            const type = response.headers.get('content-type') || '';
            if (cache && response.ok && !type.startsWith('text/html')) event.waitUntil(keep(cache, request, response.clone()));
            return response;
        } catch (error) {
            const older = await cache?.match(request, { ignoreSearch: true }); // offline: whatever version there is
            if (older) return older;
            throw error;
        }
    })());
});

// Keeps a file in place of its other versions. A cache that is full costs nothing but the next download.
async function keep(cache, request, response) {
    try {
        const path = new URL(request.url).pathname;
        await cache.put(request, response);
        for (const other of await cache.keys())
            if (other.url !== request.url && new URL(other.url).pathname === path) await cache.delete(other);
    } catch { }
}

// Safari takes a site's push permission away when a push shows nothing, also while the app is on screen.
async function mustShow() {
    try {
        const subscription = await self.registration.pushManager.getSubscription();
        return !!subscription && new URL(subscription.endpoint).hostname.endsWith('.push.apple.com');
    } catch { return false; }
}

// What the app keeps about a chat (js/notifications.js saveChats): { key, name, loads }, or null. Opened at the app's version
// with the same upgrade, so a push that comes first leaves a database the app can write.
function chatOf(key) {
    return new Promise(resolve => {
        try {
            const request = indexedDB.open('relay-messenger-push', 1);
            request.onupgradeneeded = () => request.result.createObjectStore('chats', { keyPath: 'key' });
            request.onerror = () => resolve(null);
            request.onsuccess = () => {
                const db = request.result;
                try {
                    const get = db.transaction('chats', 'readonly').objectStore('chats').get(key);
                    get.onsuccess = () => { db.close(); resolve(get.result || null); };
                    get.onerror = () => { db.close(); resolve(null); };
                } catch { db.close(); resolve(null); }
            };
        } catch { resolve(null); }
    });
}

// A push from the notification service: { v, kind, channel } for a channel text (the channel's id), { v, kind: 'dm', from: '!xxxxxxxx' }
// for a direct message, never any message text or name. One entry per channel (or per sender), which alerts again (renotify). The
// words follow the chat: "New message" when its history is on, so that the app has the message when it opens, else "New activity".
// Nothing shows while a window of the app is visible (Chrome allows that, Safari does not: there it shows without a sound): a
// message being read does not notify. A payload that can't be read still shows: a spare notification costs less than a hidden one.
self.addEventListener('push', event => {
    let payload = null;
    try { payload = event.data.json(); } catch { }
    const channel = payload && typeof payload.channel === 'string' ? payload.channel : '';
    const kind = payload && typeof payload.kind === 'string' ? payload.kind : '';
    const from = payload && typeof payload.from === 'string' ? payload.from : '';
    const direct = kind === 'dm';
    // A direct message opens the sender's thread: `d:<node number>`.
    const node = direct && /^![0-9a-fA-F]{1,8}$/.test(from) ? parseInt(from.slice(1), 16) : NaN;

    event.waitUntil((async () => {
        let reading = false;
        try {
            const windows = await self.clients.matchAll({ type: 'window', includeUncontrolled: true });
            reading = windows.some(client => client.visibilityState === 'visible');
        } catch { }
        if (reading && !await mustShow()) return;
        const chat = direct ? (Number.isNaN(node) ? null : await chatOf('dm:' + node)) : channel ? await chatOf('ch:' + channel) : null;
        const name = !direct && chat && chat.name ? chat.name : '';
        await self.registration.showNotification(direct ? 'Message' : name || 'RelayMessenger', {
            body: chat && chat.loads ? 'New message' : 'New activity',
            tag: direct ? 'dm:' + from : kind + ':' + channel,
            renotify: !reading,
            silent: reading,
            icon: 'icon-192.png',
            badge: BADGE,
            data: { conversation: direct ? (Number.isNaN(node) ? '' : 'd:' + node) : name ? 'c:' + name : '' }
        });
    })());
});

// A tap on a notification: close it and bring the app to the conversation it names (data.conversation, an id such as
// `c:Name`). Every open app window is told first ({ type: 'rm-open', conversation }, picked up by notifications.js
// listen()), then the first one is focused; with no window open a new one starts at ./#open=<id> (Pages/Index.razor takes
// it). The posting comes before the focusing because focus() throws when the click isn't a real one (a test dispatching a
// script-made event), and waitUntil throws for such an event too: the work starts first and only then asks to be waited
// for, so it runs either way.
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
