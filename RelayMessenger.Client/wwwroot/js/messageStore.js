// IndexedDB store for the chat messages kept on this device (Services/MessageArchive). Its own database, so it never
// shares a version number with layerStore.js; ui.reinstall deletes every database of the site.
// Records: { from, id, to, fromName, text, channel, isMessage, out, ts, pending, relayMs, sealed, mode, receipt, replyId, reaction }, keyed by [from, id].
// mode: 0 Broadcast (msh/), 1 Direct (web/); receipt: what the other device said about our DM (Services/Receipt.cs). A record without them is Broadcast and unheard of.
// replyId: the message it answers (0: none); reaction: it is an emoji reaction to that message (docs/reactions-plan.md).
window.relayMessenger = window.relayMessenger || {};
window.relayMessenger.messageStore = (function () {
    const STORE = 'messages';
    const database = window.relayMessenger.idb('relay-messenger-messages', 1, db => {
        if (!db.objectStoreNames.contains(STORE)) db.createObjectStore(STORE, { keyPath: ['from', 'id'] });
    });
    const read = work => database.use(db => new Promise((resolve, reject) => {
        const request = work(db.transaction(STORE, 'readonly').objectStore(STORE));
        request.onsuccess = () => resolve(request.result);
        request.onerror = () => reject(request.error);
    }));
    const write = work => database.use(db => new Promise((resolve, reject) => {
        const t = db.transaction(STORE, 'readwrite');
        work(t.objectStore(STORE));
        t.oncomplete = () => resolve();
        t.onerror = () => reject(t.error);
        t.onabort = () => reject(t.error);
    }));
    return {
        // The next `count` records in key order after { from, id } (null = from the start). Waits a task first, so the page can draw.
        getPage: async (after, count) => {
            await new Promise(r => setTimeout(r));
            return read(s => s.getAll(after ? IDBKeyRange.lowerBound([after.from, after.id], true) : null, count));
        },
        // One transaction: saves `put`, deletes `remove` ([{ from, id }]).
        write: (put, remove) => write(s => {
            for (const r of put) s.put(r);
            for (const k of remove) s.delete([k.from, k.id]);
        }),
        clear: () => write(s => s.clear()),
        // Last chance to save: .NET flushes what is waiting when the page is hidden or closing.
        onHidden: (ref) => {
            const go = () => { if (document.visibilityState === 'hidden') ref.invokeMethodAsync('PageHidden').catch(() => { }); };
            document.addEventListener('visibilitychange', go);
            window.addEventListener('pagehide', () => ref.invokeMethodAsync('PageHidden').catch(() => { }));
        },
        close: database.close,
    };
})();
