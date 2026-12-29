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

// Where our own css/js were served from: r/{release}/ in a published build (build/CacheBusting.targets moves them there), the
// site root in development. Taken from this script's own address, so modules imported later come from the same release.
window.relayMessenger.ownBase = (function () {
    const src = document.currentScript && document.currentScript.src;
    return src ? new URL('..', src).href : document.baseURI;
})();

window.relayMessenger.ui = {
    // Imports one of our own ES modules (e.g. 'js/threadTop.js') from where this release's files are, for .NET
    // (JS.InvokeAsync<IJSObjectReference>): the module object comes back as a reference.
    importOwn: function (path) { return import(new URL(path, window.relayMessenger.ownBase).href); },
    // The served release index.html's start-up check learned (window.relayMessengerServed), or null when it did not ask or got
    // no answer. Pages/Index.razor hands it to UpdateCheckService so the start-up check does not ask again.
    servedAtStart: function () { return window.relayMessengerServed || null; },
    // Settles once what is drawn shows (Interops/ScreenInterop). A frame's callback runs before its painting, hence the task after it. A page in
    // the background gets no frames.
    painted: function () {
        return new Promise(function (done) {
            if (document.hidden) { done(); return; }
            requestAnimationFrame(function () { setTimeout(done); });
            setTimeout(done, 150);
        });
    },
    // Any emoji as a reaction (ConversationsView): an input no one sees takes what the phone's keyboard types. Each input is
    // handed to .NET (OnEmojiTyped), which sends the first emoji and ignores the rest, and the input is emptied at once, so no
    // text ever builds up. While a keyboard composes (letters on Android) it is emptied when the composition ends, not during it.
    emojiCatch: function (el, ref) {
        if (!el || el.dataset.emojiCatch) return;
        el.dataset.emojiCatch = '1';
        const take = function (clear) {
            const typed = el.value;
            if (clear) el.value = '';
            if (typed) ref.invokeMethodAsync('OnEmojiTyped', typed);
        };
        el.addEventListener('input', function (e) { take(!e.isComposing); });
        el.addEventListener('compositionend', function () { el.value = ''; });
    },
    // Scrolls the app content so `el` is at the top. The first block on a page scrolls all the way to the top.
    scrollToTop: function (el) {
        if (!el) return;
        const box = el.closest('.app-content');
        if (!box) { el.scrollIntoView({ block: 'start' }); return; }
        const first = el.previousElementSibling && !el.previousElementSibling.previousElementSibling;
        const top = first ? 0 : box.scrollTop + el.getBoundingClientRect().top - box.getBoundingClientRect().top - 12;
        box.scrollTo({ top: Math.max(0, top), behavior: 'smooth' });
    },

    // Brings `el` to the top of whatever scrolls it, at once (NodesView: a node opened at its Position section). The element's
    // own scroll-margin-top keeps it clear of a sticky bar.
    scrollIntoView: function (el) {
        if (el && el.scrollIntoView) el.scrollIntoView({ block: 'start', behavior: 'instant' });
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

    // Which steps to show for a blocked permission, and whether notifications work here. An Android browser asking for
    // desktop sites (usual on a tablet) says it is Linux, so as with an iPad it is told by its touch screen.
    device: function () {
        if (window.relayMessenger.ui.isIos()) return 'ios';
        const ua = navigator.userAgent;
        return /Android/.test(ua) || (/Linux/.test(ua) && navigator.maxTouchPoints > 1) ? 'android' : 'desktop';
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
    // Shows a <dialog> (Shared/Modal.razor) over the app. .NET takes it out of the page again once it is answered.
    openDialog: function (dialog) {
        if (!dialog || !dialog.isConnected || dialog.open) return;
        const before = document.activeElement;
        if (dialog.showModal) dialog.showModal(); else dialog.setAttribute('open', ''); // Safari before 15.4
        // The dialog itself, not its first field or button: that would bring up a phone's keyboard, or put a key press on an answer.
        dialog.focus({ preventScroll: true });
        // A tap beside it is Cancel. Only one that also began there: a text selection dragged out of a field is none.
        const beside = e => {
            const box = dialog.getBoundingClientRect();
            return e.target === dialog && (e.clientX < box.left || e.clientX > box.right || e.clientY < box.top || e.clientY > box.bottom);
        };
        let began = false;
        dialog.addEventListener('pointerdown', e => { began = beside(e); });
        dialog.addEventListener('click', e => { if (began && beside(e)) dialog.dispatchEvent(new Event('cancel', { cancelable: true })); });
        const gone = new MutationObserver(() => {
            if (dialog.isConnected) return;
            gone.disconnect();
            if (document.activeElement === document.body && before && before.isConnected) before.focus({ preventScroll: true });
        });
        gone.observe(document.body, { childList: true, subtree: true });
    },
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

// Runs light through the Connection icon (Shared/ConnLight.razor; .conn-light in css/app.css) for a mesh packet: 'sent' goes up
// through the arcs, lifts off the top and fades; 'received' comes down them and rests in the dot. The light moves for about 1.55 s and is gone by 2.3 s, unhurried on
// purpose (fast is distracting). Packets that come while the light is running start nothing; the next one after that runs
// it again, and what still rests in the dot stays, so steady traffic keeps it lit without flicker.
(function () {
    const RUN = 1500, HOLD = 1500, END = 2300; // ms: the light's way through, when it starts to fade, when it is gone
    const SPEED = 1.25; // playback rate of what moves (RUN and the glow's times are divided by it); the hold and fade are real time
    const EASE = 'cubic-bezier(.35,.05,.45,1)'; // one clock for every part, or they drift apart
    const REACHES = { received: [.035, .177, .319, .453], sent: [.466, .324, .181, .048] }; // when the light gets to each arc, top first
    const calm = window.matchMedia('(prefers-reduced-motion: reduce)');
    const shown = new WeakMap(); // the drawing -> { life: its fade, run: the part that ends last, all }
    const at = function (offset, opacity, y, scale) { return { offset: offset, opacity: opacity, transform: 'translateY(' + y + 'px) scale(' + scale + ')' }; };

    window.relayMessenger.connLight = function (which) {
        if (document.visibilityState !== 'visible') return; // a hidden page would play it on return
        for (const el of document.querySelectorAll('.conn-light.conn-' + which)) {
            if (!el.animate || el.getBoundingClientRect().width === 0) continue; // the other navigation, not on screen
            const was = shown.get(el);
            if (was && was.run && was.run.playState === 'running') continue;
            // Still lit: the fade has not begun, or began under 250 ms ago (ease-in, so it has dimmed about 10%). The new run
            // brightens the dot back up rather than letting it go dark and start over, which would be the flicker.
            const lit = !!was && was.life.playState === 'running' && was.life.currentTime < HOLD + 250;
            let life;
            if (lit) { life = was.life; life.currentTime = 0; }
            else {
                if (was) was.all.forEach(function (a) { a.cancel(); });
                life = el.animate([{ opacity: 1 }, { opacity: 1, offset: HOLD / END, easing: 'ease-in' }, { opacity: 0 }], { duration: END });
            }
            const now = { life: life, run: null, all: [life] };
            shown.set(el, now);
            if (calm.matches) continue; // only what rests, fading away

            const part = function (selector) { return el.querySelector(selector); };
            const play = function (target, frames, timing) {
                const a = target.animate(frames, timing || { duration: RUN, easing: EASE, fill: 'backwards' });
                a.playbackRate = SPEED;
                now.all.push(a);
                return a;
            };
            el.querySelectorAll('.conn-arc').forEach(function (arc, i) {
                const t = REACHES[which][i];
                now.run = play(arc, [{ opacity: 0 }, { opacity: 0, offset: Math.max(0, t - .05) }, { opacity: 1, offset: t + .02 }, { opacity: 0, offset: t + .3 }, { opacity: 0 }]);
            });
            // .conn-core shows instead of the arcs and the dot while history loads; both always run, as that can change midway.
            if (which === 'received') {
                const dim = lit ? 1 : 0, size = lit ? 1.25 : 1;
                play(part('.conn-rest'), [at(0, dim, 0, size), at(.4, dim, 0, size), at(.52, 1, 0, 1.6), at(.78, 1, 0, 1.25), at(1, 1, 0, 1.25)]);
                play(part('.conn-core'), lit
                    ? [at(0, 1, 0, 1), at(.4, 1, 0, 1), at(.52, 1, 0, 1.35), at(.78, 1, 0, 1), at(1, 1, 0, 1)]
                    : [at(0, 0, -9, .8), at(.14, .8, -7.5, .9), at(.46, 1, 0, 1), at(.54, 1, 0, 1.35), at(.78, 1, 0, 1), at(1, 1, 0, 1)]);
            } else {
                play(part('.conn-core'), [at(0, 0, 0, .5), at(.14, 1, 0, 1), at(.28, .9, -2, 1), at(.46, 0, -6.5, 1.1), at(1, 0, -6.5, 1.1)]);
                // The glow stays behind the arc and goes first; the mist, soft on every side, drifts up out of it.
                const rise = { duration: 1400, delay: 540, easing: 'cubic-bezier(.3,.2,.6,1)' };
                play(part('.conn-lift'), [{ opacity: 0 }, { opacity: 1, offset: .14 }, { opacity: .75, offset: .3 }, { opacity: 0, offset: .62 }, { opacity: 0 }], rise);
                now.run = play(part('.conn-mist'), [at(0, 0, 2.2, 1), at(.2, .6, 1.4, 1), at(.45, 1, -.2, 1), at(.72, .6, -1.8, 1), at(1, 0, -3.2, 1)], rise);
            }
        }
    };
})();

// On-screen keyboard (phones): the app keeps its top fixed and the content shrinks above the keyboard, and the keyboard
// takes the bottom tabs' place. Chrome and Firefox on Android shrink the page from the viewport meta
// (interactive-widget=resizes-content, index.html). Elsewhere (iOS Safari) only the visual viewport shrinks, so the
// shell takes its height (--app-vh, css/app.css) and any pan of the page is undone.
// "Open" is measured, never taken from focus alone: closing the keyboard (Android's Back) leaves the field focused. So when
// the keyboard closes while a text field still has the focus, the field gives it up: focus then means a keyboard that is up,
// and a tap elsewhere (Send, Cancel: they focus the field only when the focus is in the composer) does not bring it back. It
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
        const was = open;
        open = full - height > minKeyboard && (open || (coarse.matches && typing));
        if (was && !open && typing) document.activeElement.blur(); // closed by Android's Back: the field lets go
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
