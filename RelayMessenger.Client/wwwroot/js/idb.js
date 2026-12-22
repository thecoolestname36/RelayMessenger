// One IndexedDB database, opened when it is first used: what messageStore.js and layerStore.js share.
window.relayMessenger = window.relayMessenger || {};
window.relayMessenger.idb = function (name, version, upgrade) {
    let opening = null;
    let closed = false;

    function open() {
        if (closed) return Promise.reject(new Error(name + ' is closed.'));
        return opening ??= new Promise((resolve, reject) => {
            const request = indexedDB.open(name, version);
            request.onupgradeneeded = () => upgrade(request.result);
            request.onerror = () => { opening = null; reject(request.error); };
            request.onsuccess = () => {
                const db = request.result;
                // The browser may close it at any time (site data cleared, a phone short of storage, a newer page upgrading
                // it): the next call opens it again, instead of every one failing until the page is reloaded.
                db.onclose = () => { opening = null; };
                db.onversionchange = () => { db.close(); opening = null; };
                resolve(db);
            };
        });
    }

    return {
        // Runs work(db) and returns what it does; once more on a new connection when this one turned out to be closed.
        use: async function (work) {
            const db = await open();
            try { return await work(db); }
            catch (error) {
                if (error?.name !== 'InvalidStateError' || closed) throw error;
                opening = null;
                return await work(await open());
            }
        },
        // Closes the database for good (until reload), so it can be deleted (ui.reinstall).
        close: async function () {
            closed = true;
            const last = opening;
            opening = null;
            try { (await last)?.close(); } catch { }
        },
    };
};
