window.relayMessenger = window.relayMessenger || {};

// One active tab per origin (Web Locks API; Interops/TabLockInterop.cs, Shared/ActiveTabGate.razor). The tab holding the
// lock is this browser's node: it connects, and it alone reads and writes the saved identity and node database. Other
// tabs wait (and start by themselves when the active tab closes) or take over with "Use here". A tab that loses the
// lock reloads, so it never goes on with an identity or node database another tab has since changed.
window.relayMessenger.tabLock = (function () {
    const name = 'relaymessenger-active-tab';
    let waiting = null; // AbortController of this tab's queued request

    // Resolves true once this tab holds the lock, false when it was not granted (ifAvailable) or the wait was cancelled.
    function hold(options) {
        return new Promise(resolve => {
            let mine = false;
            navigator.locks.request(name, options, lock => {
                if (!lock) { resolve(false); return undefined; }
                mine = true;
                resolve(true);
                return new Promise(() => { }); // held until the page goes away, or another tab takes over
            }).catch(() => {
                if (mine) location.reload(); // taken over by another tab: start again, as a waiting tab
                else resolve(false);         // our own wait was cancelled (Use here)
            });
        });
    }

    return {
        // 'active', 'waiting' (callbacks.OnActive is called when the lock comes) or 'unsupported' (no Web Locks: an
        // insecure http origin other than localhost).
        start: async function (callbacks) {
            if (!('locks' in navigator)) return 'unsupported';
            if (await hold({ ifAvailable: true })) return 'active';
            waiting = new AbortController();
            hold({ signal: waiting.signal }).then(got => {
                if (got) callbacks.invokeMethodAsync('OnActive').catch(err => console.warn('Tab lock callback failed', err));
            });
            return 'waiting';
        },
        // "Use here": takes the lock from the active tab (which reloads into waiting).
        // The queued wait is dropped only once the steal worked; if it did not, this tab still starts by itself when the
        // active tab closes.
        takeOver: async function () {
            const got = await hold({ steal: true });
            if (got) { waiting?.abort(); waiting = null; }
            return got;
        },
    };
})();
