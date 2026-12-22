// IndexedDB store for the chat messages kept on this device (Services/MessageArchive). Its own database, so it never
// shares a version number with layerStore.js; ui.reinstall deletes every database of the site.
// Records: { from, id, to, fromName, text, channel, direct, out, ts, pending, relayMs, sealed, mode, receipt, replyId, reaction }, keyed by [from, id].
// mode: 0 Broadcast (msh/), 1 Direct (web/); receipt: what the other device said about our DM (Services/Receipt.cs). A record without them is Broadcast and unheard of.
// replyId: the message it answers (0: none); reaction: it is an emoji reaction to that message (docs/reactions-plan.md).
window.relayMessenger = window.relayMessenger || {};
window.relayMessenger.messageStore = (function () {
    const DB = 'relay-messenger-messages', STORE = 'messages';
    let dbPromise = null;
    let closed = false;
    function open() {
        if (closed) return Promise.reject(new Error('Message store is closed.'));
        return dbPromise ??= new Promise((resolve, reject) => {
            const req = indexedDB.open(DB, 1);
            req.onupgradeneeded = () => {
                if (!req.result.objectStoreNames.contains(STORE)) req.result.createObjectStore(STORE, { keyPath: ['from', 'id'] });
            };
            req.onsuccess = () => resolve(req.result);
            req.onerror = () => { dbPromise = null; reject(req.error); };
        });
    }
    async function tx(fn) {
        const db = await open();
        return new Promise((resolve, reject) => {
            const t = db.transaction(STORE, 'readwrite');
            const out = fn(t.objectStore(STORE));
            t.oncomplete = () => resolve(out && out.result);
            t.onerror = () => reject(t.error);
            t.onabort = () => reject(t.error);
        });
    }
    return {
        getAll: async () => {
            const db = await open();
            return new Promise((resolve, reject) => {
                const req = db.transaction(STORE, 'readonly').objectStore(STORE).getAll();
                req.onsuccess = () => resolve(req.result);
                req.onerror = () => reject(req.error);
            });
        },
        // The next `count` records in key order after { from, id } (null = from the start). Waits a task first, so the page can draw.
        getPage: async (after, count) => {
            const db = await open();
            await new Promise(r => setTimeout(r));
            return new Promise((resolve, reject) => {
                const range = after ? IDBKeyRange.lowerBound([after.from, after.id], true) : null;
                const req = db.transaction(STORE, 'readonly').objectStore(STORE).getAll(range, count);
                req.onsuccess = () => resolve(req.result);
                req.onerror = () => reject(req.error);
            });
        },
        // One transaction: saves `put`, deletes `remove` ([{ from, id }]).
        write: (put, remove) => tx(s => {
            for (const r of put) s.put(r);
            for (const k of remove) s.delete([k.from, k.id]);
        }),
        clear: () => tx(s => s.clear()),
        // Last chance to save: .NET flushes what is waiting when the page is hidden or closing.
        onHidden: (ref) => {
            const go = () => { if (document.visibilityState === 'hidden') ref.invokeMethodAsync('PageHidden').catch(() => { }); };
            document.addEventListener('visibilitychange', go);
            window.addEventListener('pagehide', () => ref.invokeMethodAsync('PageHidden').catch(() => { }));
        },
        // Closes the database for good (until reload), so it can be deleted (ui.reinstall).
        close: async () => {
            closed = true;
            const p = dbPromise; dbPromise = null;
            if (p) { try { (await p).close(); } catch { } }
        },
    };
})();
