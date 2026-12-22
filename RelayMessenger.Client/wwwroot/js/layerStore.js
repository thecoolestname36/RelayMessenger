// IndexedDB store for imported map layers (parsed GeoJSON, which can exceed localStorage's ~5 MB), and a cache of
// packaged layers already parsed ({ id, version, layer }), so a large KMZ is parsed once, not on every load.
window.relayMessenger = window.relayMessenger || {};
window.relayMessenger.layerStore = (function () {
    const STORE = 'mapLayers', CACHE = 'layerCache';
    const database = window.relayMessenger.idb('relay-messenger', 2, db => {
        for (const name of [STORE, CACHE]) if (!db.objectStoreNames.contains(name)) db.createObjectStore(name, { keyPath: 'id' });
    });
    const run = (mode, work, store = STORE) => database.use(db => new Promise((resolve, reject) => {
        const tx = db.transaction(store, mode);
        const request = work(tx.objectStore(store));
        tx.oncomplete = () => resolve(request.result);
        tx.onerror = () => reject(tx.error);
        tx.onabort = () => reject(tx.error);
    }));
    return {
        getAll: () => run('readonly', s => s.getAll()),
        put: (layer) => run('readwrite', s => s.put(layer)),
        remove: (id) => run('readwrite', s => s.delete(id)),
        // The whole cached entry, for the map (meshMap.js syncLayers); never sent to .NET.
        getCached: async (id) => (await run('readonly', s => s.get(id), CACHE)) ?? null,
        // Only what .NET needs; the GeoJSON stays on the JS side (deserializing it in .NET took seconds).
        getCachedInfo: async (id) => {
            const e = await run('readonly', s => s.get(id), CACHE);
            return e ? { id: e.id, version: e.version, name: e.layer?.name ?? '', featureCount: e.layer?.featureCount ?? 0 } : null;
        },
        putCached: (entry) => run('readwrite', s => s.put(entry), CACHE),
        close: database.close,
    };
})();
