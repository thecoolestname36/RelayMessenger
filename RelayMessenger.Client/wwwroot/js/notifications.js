window.relayMessenger = window.relayMessenger || {};

// Web notifications for new messages while the page is not in front (docs/web-notifications-plan.md).
//
// Everything is shown through the service worker (registration.showNotification): Android Chrome refuses
// `new Notification()`, so one path serves every platform, and a tap comes back as the worker's `notificationclick`
// (service-worker.js), which posts { type: 'rm-open', conversation } to the page, picked up by listen() below.
// This is not Web Push: the running page shows the notification itself, nothing is sent from a server.
// Methods use `notifications` rather than `this`, so they work however Blazor binds the call.
(function () {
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

        // What this browser can do, without prompting.
        //   support: 'ok' | 'none' (no Notification or service worker) | 'insecure' (not https or localhost)
        //            | 'ios-browser' (iPhone/iPad in Safari: only a Home Screen app has Notification)
        //   permission: 'default' | 'granted' | 'denied'
        //   device: 'ios' | 'android' | 'desktop' (the same one the location help uses)
        read: function () {
            const device = window.relayMessenger.ui.device();
            let support = 'ok';
            if (window.isSecureContext === false) support = 'insecure';
            else if (typeof Notification === 'undefined') support = device === 'ios' ? 'ios-browser' : 'none';
            else if (!('serviceWorker' in navigator)) support = 'none';
            return { support: support, permission: support === 'ok' ? notifications._permission() : 'default', device: device };
        },

        // Asks for permission and returns the answer. Notification.requestPermission() is the first thing done: the browser
        // only prompts inside the tap (iOS Home Screen apps and Safari insist), and the .NET call is made before any await.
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
            if (!('serviceWorker' in navigator)) return { registration: null, reason: 'no-worker' };
            const found = await navigator.serviceWorker.getRegistration();
            if (!found) return { registration: null, reason: 'no-worker' };
            let timer;
            const timeout = new Promise(function (resolve) { timer = setTimeout(function () { resolve(null); }, notifications._readyTimeoutMs); });
            try {
                const ready = await Promise.race([navigator.serviceWorker.ready, timeout]);
                return ready ? { registration: ready, reason: null } : { registration: null, reason: 'error:Timed out waiting for the service worker.' };
            } finally {
                clearTimeout(timer);
            }
        },

        // Shows (or replaces, by tag) one notification. Returns 'shown', 'visible' (the page is in front: nothing shown, unless
        // force is set for the test notification), 'no-worker' or 'error:<message>'. Never rejects.
        show: async function (options) {
            try {
                const o = options || {};
                if (!o.force && document.visibilityState === 'visible') return 'visible';
                const found = await notifications._registration();
                if (!found.registration) return found.reason;
                // The page may have come back to the front while the worker was found.
                if (!o.force && document.visibilityState === 'visible') return 'visible';
                await found.registration.showNotification(o.title || '', {
                    body: o.body || '',
                    tag: o.tag || undefined,
                    renotify: !!o.tag,          // a new message with the same tag alerts again; renotify needs a tag
                    icon: 'icon-192.png',       // no badge: Android draws it from the image's alpha, and the opaque icon would be a white square
                    data: { conversation: o.conversation || '' }
                });
                return 'shown';
            } catch (e) {
                return 'error:' + ((e && e.message) || String(e));
            }
        },

        // Best effort: closes the notification(s) with this tag. Never rejects.
        close: async function (tag) {
            try {
                if (!tag || !('serviceWorker' in navigator)) return;
                const registration = await navigator.serviceWorker.getRegistration();
                if (!registration) return;
                for (const n of await registration.getNotifications({ tag: tag })) n.close();
            } catch (e) { /* nothing to close */ }
        },

        // Best effort: closes every notification this app has shown. Never rejects.
        closeAll: async function () {
            try {
                if (!('serviceWorker' in navigator)) return;
                const registration = await navigator.serviceWorker.getRegistration();
                if (!registration) return;
                for (const n of await registration.getNotifications()) n.close();
            } catch (e) { /* nothing to close */ }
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
