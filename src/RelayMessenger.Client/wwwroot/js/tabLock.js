window.relayMessenger = window.relayMessenger || {};

// One active tab per origin (Web Locks API; Interops/TabLockInterop.cs, Shared/ActiveTabGate.razor). The tab holding the
// lock is this browser's node: it connects, and it alone reads and writes the saved identity and node database.
// The newest instance wins: a tab (or the installed app's window) that starts while another holds the lock takes it at
// once (steal), with no prompt. The tab it was taken from reloads, so it never goes on with an identity or node database
// the new tab may change, and comes back waiting: it remembers the loss in its sessionStorage (`rm_lock_lost`, one tab's
// own, kept across its reloads) and does not steal back, or two tabs would take the node from each other forever. A
// waiting tab starts by itself when the active tab closes, or takes over with "Use here". Becoming active clears the mark.
window.relayMessenger.tabLock = (function () {
    const name = 'relaymessenger-active-tab';
    const lostKey = 'rm_lock_lost';
    let waiting = null; // AbortController of this tab's queued request

    // sessionStorage can throw (storage blocked): then the mark reads as set, so this tab waits as it always did.
    function lost() {
        try { return sessionStorage.getItem(lostKey) === '1'; } catch { return true; }
    }
    function setLost() {
        try { sessionStorage.setItem(lostKey, '1'); } catch { }
    }
    function clearLost() {
        try { sessionStorage.removeItem(lostKey); } catch { }
    }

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
                if (mine) { setLost(); location.reload(); } // taken over by a newer tab: start again, waiting
                else resolve(false);                        // our own wait was cancelled (Use here), or a steal failed
            });
        });
    }

    return {
        // 'active', 'waiting' (callbacks.OnActive is called when the lock comes) or 'unsupported' (no Web Locks: an
        // insecure http origin other than localhost).
        start: async function (callbacks) {
            if (!('locks' in navigator)) return 'unsupported';
            if (await hold({ ifAvailable: true })) { clearLost(); return 'active'; }
            // Another tab is the node. A fresh start is the newest instance and takes over; a tab that was just replaced
            // waits instead.
            if (!lost() && await hold({ steal: true })) return 'active';
            waiting = new AbortController();
            hold({ signal: waiting.signal }).then(got => {
                if (!got) return;
                clearLost();
                callbacks.invokeMethodAsync('OnActive').catch(err => console.warn('Tab lock callback failed', err));
            });
            return 'waiting';
        },
        // "Use here": takes the lock from the active tab (which reloads into waiting).
        // The queued wait is dropped only once the steal worked; if it did not, this tab still starts by itself when the
        // active tab closes.
        takeOver: async function () {
            const got = await hold({ steal: true });
            if (got) { waiting?.abort(); waiting = null; clearLost(); }
            return got;
        },
    };
})();
