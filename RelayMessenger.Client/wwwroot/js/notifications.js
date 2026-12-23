window.relayMessenger = window.relayMessenger || {};

// Push notifications (docs/push-notifications-poc-plan.md): support, permission, this browser's push subscription and taps.
// The page never shows a notification itself: the push service sends, the service worker shows (service-worker.js), and a tap
// comes back as the worker posting { type: 'rm-open', conversation } to the page, picked up by listen() below.
// Methods use `notifications` rather than `this`, so they work however Blazor binds the call.
(function () {
    const toBase64Url = function (buffer) {
        return btoa(String.fromCharCode.apply(null, new Uint8Array(buffer))).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
    };

    const fromBase64Url = function (text) {
        const base64 = text.replace(/-/g, '+').replace(/_/g, '/');
        return Uint8Array.from(atob(base64 + '='.repeat((4 - base64.length % 4) % 4)), function (c) { return c.charCodeAt(0); });
    };

    const describe = function (subscription) {
        return { endpoint: subscription.endpoint, p256dh: toBase64Url(subscription.getKey('p256dh')), auth: toBase64Url(subscription.getKey('auth')) };
    };

    // The subscription there is now, or null. Never makes one.
    const current = async function () {
        if (!('serviceWorker' in navigator)) return null;
        const registration = await navigator.serviceWorker.getRegistration();
        return registration && registration.pushManager ? registration.pushManager.getSubscription() : null;
    };

    let chatsDatabase = null;

    const notifications = {
        _readyTimeoutMs: 5000,
        _listener: null,

        // The permission now, without asking. Browsers that lack Notification report 'default'.
        _permission: function () {
            try {
                return typeof Notification !== 'undefined' && Notification.permission ? Notification.permission : 'default';
            } catch (e) {
                return 'default';
            }
        },

        // What this browser can do, without prompting: supported (https or localhost, with Notification, a service worker
        // and PushManager), permission 'default' | 'granted' | 'denied', device 'ios' | 'android' | 'desktop'.
        read: function () {
            const supported = window.isSecureContext !== false && typeof Notification !== 'undefined'
                && 'serviceWorker' in navigator && typeof window.PushManager !== 'undefined';
            return { supported: supported, permission: notifications._permission(), device: window.relayMessenger.ui.device() };
        },

        // Asks for permission and returns the answer. Notification.requestPermission() is the first thing done: the browser
        // only prompts inside the tap, and the .NET call is made before any await.
        // Safari before 15 takes a callback and returns nothing; the others return a promise.
        request: function () {
            return new Promise(function (resolve) {
                try {
                    const asked = Notification.requestPermission(resolve);
                    if (asked && typeof asked.then === 'function') asked.then(resolve, function () { resolve(notifications._permission()); });
                } catch (e) {
                    resolve(notifications._permission());
                }
            });
        },

        // The worker's registration once it is active, or null (no worker registered, or not active within a few seconds).
        // navigator.serviceWorker.ready never resolves when nothing is registered, so getRegistration() goes first.
        _registration: async function () {
            if (!('serviceWorker' in navigator)) return null;
            if (!await navigator.serviceWorker.getRegistration()) return null;
            let timer;
            const timeout = new Promise(function (resolve) { timer = setTimeout(function () { resolve(null); }, notifications._readyTimeoutMs); });
            try {
                return await Promise.race([navigator.serviceWorker.ready, timeout]);
            } finally {
                clearTimeout(timer);
            }
        },

        // This browser's push subscription for the service's VAPID public key (base64url), made if there is none. One made
        // for another key is replaced (subscribe() would throw). Null without a worker; rejects when the browser refuses.
        subscribe: async function (vapidPublicKey) {
            const registration = await notifications._registration();
            if (!registration || !registration.pushManager) return null;
            const key = fromBase64Url(vapidPublicKey);
            let subscription = await registration.pushManager.getSubscription();
            const used = subscription && subscription.options && subscription.options.applicationServerKey;
            if (used && toBase64Url(used) !== toBase64Url(key)) {
                await subscription.unsubscribe();
                subscription = null;
            }
            if (!subscription) subscription = await registration.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: key });
            return describe(subscription);
        },

        subscription: async function () {
            const subscription = await current();
            return subscription ? describe(subscription) : null;
        },

        // Best effort: never rejects.
        unsubscribe: async function () {
            try {
                const subscription = await current();
                if (subscription) await subscription.unsubscribe();
            } catch (e) { /* the service deletes an endpoint the push service no longer knows */ }
        },

        // Closes the notifications of one conversation (data.conversation, as service-worker.js sets it: `c:Name` or `d:node`),
        // only while the page is on screen, as the user then has the thread in front of them. Returns how many; never rejects.
        closeFor: async function (conversation) {
            try {
                if (document.visibilityState !== 'visible' || !('serviceWorker' in navigator)) return 0;
                const registration = await navigator.serviceWorker.getRegistration();
                if (!registration || typeof registration.getNotifications !== 'function') return 0;
                let closed = 0;
                for (const notification of await registration.getNotifications()) {
                    if (notification.data && notification.data.conversation === conversation) { notification.close(); closed++; }
                }
                return closed;
            } catch (e) {
                return 0;
            }
        },

        // Keeps the chats the service worker words a push with (Services/Notifications/ChatDirectory): { key, name, loads },
        // replaced as a whole. service-worker.js reads the same database. Never rejects.
        saveChats: async function (chats) {
            try {
                chatsDatabase ??= window.relayMessenger.idb('relay-messenger-push', 1, function (db) {
                    if (!db.objectStoreNames.contains('chats')) db.createObjectStore('chats', { keyPath: 'key' });
                });
                await chatsDatabase.use(function (db) {
                    return new Promise(function (resolve, reject) {
                        const t = db.transaction('chats', 'readwrite');
                        const store = t.objectStore('chats');
                        store.clear();
                        for (const chat of chats) store.put(chat);
                        t.oncomplete = function () { resolve(); };
                        t.onerror = function () { reject(t.error); };
                        t.onabort = function () { reject(t.error); };
                    });
                });
            } catch (e) { /* a notification says "New activity" and names no channel */ }
        },

        // Calls ref.OnNotificationOpened(conversationId) when a notification is tapped (the worker's 'rm-open' message).
        // startMessages() releases messages the worker posted before Blazor was ready (a tap that launched the app).
        // Listening again replaces the earlier listener.
        listen: function (ref) {
            if (!('serviceWorker' in navigator)) return false;
            notifications.unlisten();
            const handler = function (event) {
                const data = event.data;
                if (!data || data.type !== 'rm-open' || typeof data.conversation !== 'string' || !data.conversation) return;
                ref.invokeMethodAsync('OnNotificationOpened', data.conversation).catch(function () { });
            };
            navigator.serviceWorker.addEventListener('message', handler);
            notifications._listener = handler;
            if (typeof navigator.serviceWorker.startMessages === 'function') navigator.serviceWorker.startMessages();
            return true;
        },

        // Stops listening (the interop's disposal).
        unlisten: function () {
            if (notifications._listener && 'serviceWorker' in navigator) navigator.serviceWorker.removeEventListener('message', notifications._listener);
            notifications._listener = null;
        }
    };

    window.relayMessenger.notifications = notifications;
})();
