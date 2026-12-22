// What the big map (meshMap.js) and the small map in a node's details (miniMap.js) share: loading MapLibre GL, the colours
// of a node's chip and the circle of an approximate position.
//
// MapLibre is not part of the startup download: it is loaded on first use, once for both maps, from a folder named by
// version so browsers keep it cached across our releases.
window.relayMessenger = window.relayMessenger || {};

(function () {
    const LIB_DIR = 'lib/maplibre-gl-6.21.0/';
    const LOAD_TIMEOUT_MS = 30000;

    // Concurrent callers wait on one load, and a failed load can be tried again.
    let libPromise = null, loadAttempts = 0;

    function hasWebGl2() {
        try {
            const gl = document.createElement('canvas').getContext('webgl2');
            if (!gl) return false;
            const lose = gl.getExtension('WEBGL_lose_context'); // give the context back; the map makes its own
            if (lose) lose.loseContext();
            return true;
        } catch { return false; }
    }

    function loadCss(href) {
        if ([...document.querySelectorAll('link[rel=stylesheet]')].some(l => l.href === href)) return Promise.resolve();
        return new Promise((resolve, reject) => {
            const link = document.createElement('link');
            link.rel = 'stylesheet';
            link.href = href;
            link.onload = () => resolve();
            link.onerror = () => { link.remove(); reject(new Error('css')); };
            document.head.appendChild(link);
        });
    }

    async function importLib(attempt) {
        if (!hasWebGl2()) throw new Error("This browser can't show the map: WebGL 2 is turned off or not supported.");
        const base = new URL(LIB_DIR, document.baseURI);
        // A failed import() may be remembered by the browser, so a retry asks for a different URL.
        const moduleUrl = new URL('maplibre-gl.mjs', base).href + (attempt ? '?retry=' + attempt : '');
        let timer;
        const timeout = new Promise((_, reject) => { timer = setTimeout(() => reject(new Error('timeout')), LOAD_TIMEOUT_MS); });
        try {
            const [mod] = await Promise.race([
                Promise.all([import(moduleUrl), loadCss(new URL('maplibre-gl.css', base).href)]),
                timeout,
            ]);
            return mod.default || mod;
        } catch (err) {
            console.warn('MapLibre could not be loaded', err);
            throw new Error(err && err.message === 'timeout'
                ? 'Timed out loading the map (offline?).'
                : 'Could not load the map (offline?).');
        } finally {
            clearTimeout(timer);
        }
    }

    function load() {
        if (libPromise) return libPromise;
        const p = importLib(loadAttempts++);
        libPromise = p;
        p.catch(() => { if (libPromise === p) libPromise = null; });
        return p;
    }

    // Port of Meshtastic-Android core/model NodeColors.nodeColorsFromNum: background = node num RGB,
    // foreground black/white by perceived brightness.
    function nodeColors(id) {
        const n = Number(id) >>> 0;
        const r = (n >> 16) & 0xff, g = (n >> 8) & 0xff, b = n & 0xff;
        const brightness = (r * 0.299 + g * 0.587 + b * 0.114) / 255;
        return { bg: `rgb(${r},${g},${b})`, fg: brightness > 0.5 ? '#000' : '#fff' };
    }

    // Closed ring of `steps` points on the ground, `radiusM` from the centre.
    function circleRing(lat, lng, radiusM, steps) {
        const toRad = Math.PI / 180, d = radiusM / 6371000, la = lat * toRad;
        const ring = [];
        for (let i = 0; i < steps; i++) {
            const th = (i / steps) * 2 * Math.PI;
            const la2 = Math.asin(Math.sin(la) * Math.cos(d) + Math.cos(la) * Math.sin(d) * Math.cos(th));
            const lo2 = lng * toRad + Math.atan2(Math.sin(th) * Math.sin(d) * Math.cos(la), Math.cos(d) - Math.sin(la) * Math.sin(la2));
            ring.push([lo2 / toRad, la2 / toRad]);
        }
        ring.push(ring[0]);
        return ring;
    }

    window.relayMessenger.mapLib = { load, nodeColors, circleRing };
})();
