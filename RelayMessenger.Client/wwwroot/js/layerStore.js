// IndexedDB store for imported map layers (parsed GeoJSON, which can exceed localStorage's ~5 MB), and a cache of
// packaged layers already parsed ({ id, version, layer }), so a large KMZ is parsed once, not on every load.
window.relayMessenger = window.relayMessenger || {};
window.relayMessenger.layerStore = (function () {
    const DB = 'relay-messenger', STORE = 'mapLayers', CACHE = 'layerCache';
    let dbPromise = null;
    let closed = false;
    function open() {
        if (closed) return Promise.reject(new Error('Layer store is closed.'));
        return dbPromise ??= new Promise((resolve, reject) => {
            const req = indexedDB.open(DB, 2);
            req.onupgradeneeded = () => {
                const db = req.result;
                for (const name of [STORE, CACHE]) if (!db.objectStoreNames.contains(name)) db.createObjectStore(name, { keyPath: 'id' });
            };
            req.onsuccess = () => resolve(req.result);
            req.onerror = () => { dbPromise = null; reject(req.error); };
        });
    }
    async function run(mode, fn, store = STORE) {
        const db = await open();
        return new Promise((resolve, reject) => {
            const tx = db.transaction(store, mode);
            const req = fn(tx.objectStore(store));
            tx.oncomplete = () => resolve(req ? req.result : undefined);
            tx.onerror = () => reject(tx.error);
            tx.onabort = () => reject(tx.error);
        });
    }
    return {
        getAll: () => run('readonly', s => s.getAll()),
        put: (layer) => run('readwrite', s => s.put(layer)),
        remove: (id) => run('readwrite', s => s.delete(id)),
        // The whole cached entry, for the map (googleMaps.js syncLayers); never sent to .NET.
        getCached: async (id) => (await run('readonly', s => s.get(id), CACHE)) ?? null,
        // Only what .NET needs; the GeoJSON stays on the JS side (deserializing it in .NET took seconds).
        getCachedInfo: async (id) => {
            const e = await run('readonly', s => s.get(id), CACHE);
            return e ? { id: e.id, version: e.version, name: e.layer?.name ?? '', featureCount: e.layer?.featureCount ?? 0 } : null;
        },
        putCached: (entry) => run('readwrite', s => s.put(entry), CACHE),
        // Closes the database for good (until reload), so it can be deleted (ui.reinstall).
        close: async () => {
            closed = true;
            const p = dbPromise; dbPromise = null;
            if (p) { try { (await p).close(); } catch { } }
        },
    };
})();
