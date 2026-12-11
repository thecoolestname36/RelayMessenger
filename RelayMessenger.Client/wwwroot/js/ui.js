window.relayMessenger = window.relayMessenger || {};

// localStorage as the app's .NET code uses it (Interops/StorageInterop.cs). `close` ends all writing until the page is
// reloaded (ui.reinstall): what is saved after the storage was cleared, e.g. on pagehide, must not reach the new install.
window.relayMessenger.storage = (function () {
    let closed = false;
    return {
        getItem: function (key) { return localStorage.getItem(key); },
        setItem: function (key, value) { if (!closed) localStorage.setItem(key, value); },
        close: function () { closed = true; }
    };
})();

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

    // Which steps to show for a blocked permission.
    device: function () {
        return window.relayMessenger.ui.isIos() ? 'ios' : /Android/.test(navigator.userAgent) ? 'android' : 'desktop';
    },

    // Calls ref.OnAppVisible() each time the page comes back to the foreground (an installed app resumed, a tab switched
    // back to, a window clicked back into focus, a page restored from the back/forward cache or thawed by the browser)
    // and when the network comes back while it is in front. Pages/Index.razor uses it to check the relay connection
    // (IMqttService.ResumeAsync) and to look for a new release (Services/UpdateCheckService). Both cope with several of
    // these firing together.
    onVisible: function (ref) {
        const notify = function () {
            if (document.visibilityState === 'visible') ref.invokeMethodAsync('OnAppVisible').catch(function () { });
        };
        document.addEventListener('visibilitychange', notify);
        document.addEventListener('resume', notify);
        window.addEventListener('focus', notify);
        window.addEventListener('online', notify);
        window.addEventListener('pageshow', function (e) { if (e.persisted) notify(); });
    },

    // Calls ref.OnVisibilityChanged(visible) each time the page is hidden or shown again (tab switch, minimised window, a
    // phone locked or the app sent away). Returns whether the page is visible now. Services/History/HistorySync stops
    // streaming history while hidden. Unlike onVisible this also reports "hidden".
    onVisibility: function (ref) {
        document.addEventListener('visibilitychange', function () {
            ref.invokeMethodAsync('OnVisibilityChanged', document.visibilityState === 'visible').catch(function () { });
        });
        return document.visibilityState === 'visible';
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
        // The app keeps running until the reload; make sure nothing it saves in the meantime survives.
        window.relayMessenger.storage.close();
        wipeStorage();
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

// On-screen keyboard (phones): the app keeps its top fixed and the content shrinks above the keyboard, and the keyboard
// takes the bottom tabs' place. Chrome and Firefox on Android shrink the page from the viewport meta
// (interactive-widget=resizes-content, index.html). Elsewhere (iOS Safari) only the visual viewport shrinks, so the
// shell takes its height (--app-vh, css/app.css) and any pan of the page is undone.
// "Open" is measured, never taken from focus alone: closing the keyboard (Android's Back) leaves the field focused. It
// opens when a text field has focus on a touch screen and the viewport is much shorter than the window's own height at
// this width (--full-vh), and closes when the height comes back. Then <html> has .kbd-open (Blazor never rewrites <html>).
// The window's own height follows it while no field is in use (split screen, a resized window); while typing, the
// tallest seen is kept.
(function () {
    const vv = window.visualViewport;
    if (!vv) return;
    const root = document.documentElement;
    const coarse = window.matchMedia('(pointer: coarse)');
    const minKeyboard = 150; // more than a browser's own bars take when they slide in, less than any keyboard
    const windowHeight = new Map(); // viewport width (so each orientation) -> the height with no keyboard
    let open = false;
    const isTextField = function (el) {
        if (!el || el.disabled || el.readOnly) return false;
        if (el.isContentEditable || el.tagName === 'TEXTAREA') return true;
        return el.tagName === 'INPUT' && !/^(checkbox|radio|range|button|submit|reset|file|color|image|hidden)$/i.test(el.type || 'text');
    };
    const fit = function () {
        // Pinch zoom also shrinks the visual viewport: the layout must not follow it, and the user may pan freely.
        if (Math.abs(vv.scale - 1) > 0.01) { root.style.removeProperty('--app-vh'); return; }
        const width = Math.round(vv.width);
        const height = Math.round(vv.height);
        const typing = isTextField(document.activeElement);
        let full = windowHeight.get(width);
        // Rotated with the keyboard up, to a width not seen yet: take it to be a keyboard taller than this, until it grows.
        if (full === undefined && open && typing) full = height + minKeyboard + 1;
        full = full === undefined || (!open && !typing) ? height : Math.max(full, height);
        windowHeight.set(width, full);
        // Once open, losing focus does not close it at once: the tabs would show above a keyboard still sliding away.
        open = full - height > minKeyboard && (open || (coarse.matches && typing));
        root.style.setProperty('--app-vh', height + 'px');
        root.style.setProperty('--full-vh', full + 'px');
        root.classList.toggle('kbd-open', open);
        // The page itself never scrolls (every view scrolls inside the shell): undo the browser's pan to the field.
        if (window.scrollY !== 0 || window.scrollX !== 0) window.scrollTo(0, 0);
    };
    vv.addEventListener('resize', fit);
    vv.addEventListener('scroll', fit);
    document.addEventListener('focusin', fit); // the keyboard may already be up
    // A second after focus has left, no keyboard is still up: a page that is short then is just a shorter window.
    document.addEventListener('focusout', function () {
        setTimeout(function () {
            if (!open || isTextField(document.activeElement)) return;
            open = false;
            fit();
        }, 1000);
    });
    fit();
})();
