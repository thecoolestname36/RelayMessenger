window.relayMessenger = window.relayMessenger || {};

window.relayMessenger.geolocation = {
    _toPlain: function (pos) {
        const c = pos.coords;
        return {
            latitude: c.latitude,
            longitude: c.longitude,
            altitude: c.altitude === null || c.altitude === undefined ? null : c.altitude,
            accuracy: c.accuracy === null || c.accuracy === undefined ? null : c.accuracy
        };
    },

    // Why geolocation cannot work at all here, or null. Insecure origins (plain http other than localhost) have no geolocation.
    _unavailable: function () {
        if (window.isSecureContext === false)
            return 'Location needs a secure connection (HTTPS or localhost), and this page is not secure.';
        if (!navigator.geolocation)
            return 'This browser has no location support.';
        return null;
    },

    // Permission denial (code 1) gets one fixed message the app recognises ("denied"), whatever the browser says.
    _message: function (err) {
        const code = err && err.code;
        if (code === 1) return 'Location permission denied.';
        if (code === 2) return 'Your position is not available right now (no GPS or network location). Check that location services are on.';
        if (code === 3) return 'Timed out waiting for a location fix. Try again, or move somewhere with a clearer view of the sky.';
        return (err && err.message) || 'Geolocation failed (code ' + code + ').';
    },

    // One position. Must be called straight from a user gesture the first time (iOS Safari and installed PWAs only show
    // the permission prompt from one). The timeout only starts once the user has answered the prompt in current browsers,
    // but is generous anyway. A high-accuracy fix that times out or is unavailable (desktops without GPS) is retried with
    // coarse accuracy; a denial is never retried.
    getCurrentPosition: function () {
        const geo = window.relayMessenger.geolocation;
        return new Promise((resolve, reject) => {
            const why = geo._unavailable();
            if (why) { reject(new Error(why)); return; }
            const ask = (high, timeout, onFail) => {
                try {
                    navigator.geolocation.getCurrentPosition(
                        pos => resolve(geo._toPlain(pos)),
                        err => onFail(err),
                        { enableHighAccuracy: high, timeout: timeout, maximumAge: 10000 });
                } catch (e) {
                    reject(new Error(geo._message({ code: 2, message: e && e.message })));
                }
            };
            ask(true, 30000, err => {
                if (err && (err.code === 2 || err.code === 3))
                    ask(false, 30000, err2 => reject(new Error(geo._message(err2))));
                else
                    reject(new Error(geo._message(err)));
            });
        });
    },

    // Called straight from a user gesture when the user turns sharing on, so it can raise the permission prompt.
    watchPosition: function (dotNetRef) {
        const geo = window.relayMessenger.geolocation;
        const tell = (method, ...args) => {
            try { dotNetRef.invokeMethodAsync(method, ...args).catch(() => { }); } catch { /* disposed */ }
        };
        const why = geo._unavailable();
        if (why) { tell('OnPositionError', why); return -1; }
        try {
            // A long timeout: a watch's timeout also fires while waiting for the first fix, and would show an error
            // for a user who is just slow to answer the prompt.
            return navigator.geolocation.watchPosition(
                pos => {
                    const p = geo._toPlain(pos);
                    tell('OnPosition', p.latitude, p.longitude, p.altitude, p.accuracy ?? 0);
                },
                err => tell('OnPositionError', geo._message(err)),
                { enableHighAccuracy: true, timeout: 60000, maximumAge: 10000 });
        } catch (e) {
            tell('OnPositionError', geo._message({ code: 2, message: e && e.message }));
            return -1;
        }
    },

    // 'granted' | 'prompt' | 'denied' | 'unsupported' (no Permissions API for geolocation, or it threw, as Safari can)
    // | 'insecure' (not a secure context) | 'unavailable' (no navigator.geolocation). Never shows a permission prompt.
    permissionState: async function () {
        if (window.isSecureContext === false) return 'insecure';
        if (!navigator.geolocation) return 'unavailable';
        try {
            if (!navigator.permissions || !navigator.permissions.query) return 'unsupported';
            const status = await navigator.permissions.query({ name: 'geolocation' });
            return status && status.state ? status.state : 'unsupported';
        } catch {
            return 'unsupported';
        }
    },

    clearWatch: function (id) {
        if (navigator.geolocation && id !== null && id >= 0) navigator.geolocation.clearWatch(id);
    }
};
