window.relayMessenger = window.relayMessenger || {};

window.relayMessenger.ui = {
    // Scrolls the app content so `el` is at the top. The first block on a page scrolls all the way to the top.
    scrollToTop: function (el) {
        if (!el) return;
        const box = el.closest('.app-content');
        if (!box) { el.scrollIntoView({ block: 'start' }); return; }
        const first = el.previousElementSibling && !el.previousElementSibling.previousElementSibling;
        const top = first ? 0 : box.scrollTop + el.getBoundingClientRect().top - box.getBoundingClientRect().top - 12;
        box.scrollTo({ top: Math.max(0, top), behavior: 'smooth' });
    },

    // Whether a CSS media query matches now (e.g. which sidebar width is on screen).
    matches: function (query) {
        return window.matchMedia(query).matches;
    },

    // iPhone, iPod and iPad (iPadOS reports itself as a Mac, so it is told by its touch screen). Chat on the map is
    // not offered there: the keyboard shifts the whole page instead of covering the map.
    isIos: function () {
        return /iPad|iPhone|iPod/.test(navigator.userAgent) || (navigator.platform === 'MacIntel' && navigator.maxTouchPoints > 1);
    },

    // Calls ref.OnAppVisible() each time the page comes back to the foreground: an installed app resumed, a tab switched
    // back to, a window clicked back into focus, a page restored from the back/forward cache or thawed by the browser.
    // Pages/Index.razor uses it to look for a new release (Services/UpdateCheckService, which skips repeats within 30 s,
    // so several of these firing together cost one request).
    onVisible: function (ref) {
        const notify = function () {
            if (document.visibilityState === 'visible') ref.invokeMethodAsync('OnAppVisible').catch(function () { });
        };
        document.addEventListener('visibilitychange', notify);
        document.addEventListener('resume', notify);
        window.addEventListener('focus', notify);
        window.addEventListener('pageshow', function (e) { if (e.persisted) notify(); });
    },

    // Channel share (Conversations → thread → share): the system share sheet where there is one (phones, some desktops).
    canShare: function () {
        return typeof navigator.share === 'function';
    },

    // 'shared', 'cancelled' (the user closed the sheet) or 'failed'.
    share: async function (title, text, url) {
        try {
            await navigator.share({ title, text, url });
            return 'shared';
        } catch (e) {
            return e && e.name === 'AbortError' ? 'cancelled' : 'failed';
        }
    },

    // Copies text; plain HTTP has no clipboard API, so a hidden text box and the old copy command stand in there.
    copyText: async function (text) {
        try {
            await navigator.clipboard.writeText(text);
            return true;
        } catch { }
        try {
            const box = document.createElement('textarea');
            box.value = text;
            box.setAttribute('readonly', '');
            box.style.position = 'fixed';
            box.style.opacity = '0';
            document.body.appendChild(box);
            box.select();
            const ok = document.execCommand('copy');
            box.remove();
            return ok;
        } catch {
            return false;
        }
    },

    // Field troubleshooting (Connection → long-press the version): erases everything this site keeps in the
    // browser, then reloads a fresh copy of the app. Browser permissions and the HTTP cache cannot be cleared from
    // a page; index.html is served no-cache and everything else has versioned URLs, so the reload fetches the
    // current release anyway.
    reinstall: async function () {
        const quietly = async (fn) => { try { await fn(); } catch { } };
        const wipeStorage = () => {
            quietly(() => localStorage.clear());
            quietly(() => sessionStorage.clear());
        };

        await quietly(() => window.relayMessenger.layerStore?.close());
        await quietly(() => window.relayMessenger.messageStore?.close());
        wipeStorage();
        // The app keeps running until the reload; make sure nothing it saves in the meantime survives.
        quietly(() => { Storage.prototype.setItem = function () { }; });

        const steps = [];
        if ('caches' in window) {
            steps.push(quietly(async () => Promise.all((await caches.keys()).map(k => caches.delete(k)))));
        }
        if (navigator.serviceWorker) {
            steps.push(quietly(async () => Promise.all((await navigator.serviceWorker.getRegistrations()).map(r => r.unregister()))));
        }
        if (window.indexedDB) {
            steps.push(quietly(async () => {
                const names = new Set(['relay-messenger']);
                if (indexedDB.databases) (await indexedDB.databases()).forEach(d => d.name && names.add(d.name));
                await Promise.all([...names].map(name => new Promise(resolve => {
                    const req = indexedDB.deleteDatabase(name);
                    req.onsuccess = req.onerror = () => resolve();
                    // Still open somewhere: the delete goes ahead once it closes, which the reload does.
                    req.onblocked = () => setTimeout(resolve, 500);
                })));
            }));
        }
        document.cookie.split(';').map(c => c.split('=')[0].trim()).filter(Boolean)
            .forEach(n => { document.cookie = n + '=; Max-Age=0; path=/'; });

        // Never hang on a stuck step: give up waiting after 5 s and reload anyway.
        await Promise.race([Promise.allSettled(steps), new Promise(r => setTimeout(r, 5000))]);
        wipeStorage();
        location.reload();
    }
};
